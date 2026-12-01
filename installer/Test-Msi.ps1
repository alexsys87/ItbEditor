# Checks MSI UI metadata and installed shortcut without opening the application, and the command line
# tool (on the system PATH) when the publish directory has itbeditor-cli.exe.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$MsiPath,
    [Parameter(Mandatory)][string]$PublishDirectory,
    [Parameter(Mandatory)][string]$InstallDirectory,
    [string]$LogDirectory = 'artifacts/msi-logs'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$msi = (Resolve-Path -LiteralPath $MsiPath).Path
$publish = (Resolve-Path -LiteralPath $PublishDirectory).Path
$install = Join-Path ([IO.Path]::GetFullPath($InstallDirectory)) 'Custom install path'
$logs = [IO.Path]::GetFullPath($LogDirectory)
if (Test-Path -LiteralPath $install) { throw 'Use a new, empty installation test directory.' }
New-Item -ItemType Directory -Force -Path $logs | Out-Null

$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.OpenDatabase($msi, 0)
function Get-MsiValue([string]$Query) {
    $view = $database.OpenView($Query)
    try {
        [void]$view.Execute()
        $record = $view.Fetch()
        if ($null -eq $record) { return $null }
        try { return $record.StringData(1) }
        finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($record) }
    } finally {
        [void]$view.Close()
        [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($view)
    }
}
try {
    $productName = Get-MsiValue 'SELECT `Value` FROM `Property` WHERE `Property` = ''ProductName'''
    foreach ($dialog in @('WelcomeDlg', 'InstallDirDlg', 'BrowseDlg', 'VerifyReadyDlg', 'ExitDialog')) {
        if (-not (Get-MsiValue "SELECT ``Dialog`` FROM ``Dialog`` WHERE ``Dialog`` = '$dialog'")) {
            throw "Missing MSI wizard dialog: $dialog"
        }
    }
    $installDirBinding = Get-MsiValue 'SELECT `Value` FROM `Property` WHERE `Property` = ''WIXUI_INSTALLDIR'''
    Write-Host "MSI directory binding: $($installDirBinding | ConvertTo-Json -Compress)"
    if ($installDirBinding -ne 'INSTALLFOLDER') {
        throw 'The directory selection dialog is not bound to INSTALLFOLDER.'
    }
    if ((Get-MsiValue 'SELECT `Argument` FROM `ControlEvent` WHERE `Dialog_` = ''WelcomeDlg'' AND `Control_` = ''Next'' AND `Event` = ''NewDialog'' AND `Condition` = ''NOT Installed'' AND `Ordering` = 3') -ne 'InstallDirDlg') {
        throw 'Welcome must lead directly to directory selection.'
    }
    if ((Get-MsiValue 'SELECT `Argument` FROM `ControlEvent` WHERE `Dialog_` = ''InstallDirDlg'' AND `Control_` = ''ChangeFolder'' AND `Event` = ''SpawnDialog''') -ne 'BrowseDlg') {
        throw 'The folder browse button is not connected to BrowseDlg.'
    }
    if ((Get-MsiValue 'SELECT `Icon_` FROM `Shortcut` WHERE `Shortcut` = ''StartMenuShortcut''') -ne 'ItbEditor.exe') {
        throw 'The shortcut must reference the embedded icon with an exe extension.'
    }
    if ((Get-MsiValue 'SELECT `IconIndex` FROM `Shortcut` WHERE `Shortcut` = ''StartMenuShortcut''') -ne '0') {
        throw 'The shortcut icon index must be zero.'
    }
    if ((Get-MsiValue 'SELECT `Icon_` FROM `Shortcut` WHERE `Shortcut` = ''DesktopShortcut''') -ne 'ItbEditor.exe') {
        throw 'The desktop shortcut must reference the embedded icon with an exe extension.'
    }
    if ((Get-MsiValue 'SELECT `IconIndex` FROM `Shortcut` WHERE `Shortcut` = ''DesktopShortcut''') -ne '0') {
        throw 'The desktop shortcut icon index must be zero.'
    }
    if (-not (Get-MsiValue 'SELECT `Name` FROM `Icon` WHERE `Name` = ''ItbEditor.exe''')) {
        throw 'The MSI does not contain the shortcut icon.'
    }
    Write-Host 'MSI wizard metadata verified: destination folder, browse dialog, navigation and embedded shortcut icon.'
    $major = if ($productName -match '\.NET (\d+)') { $Matches[1] } else { throw "Cannot read the .NET version from '$productName'." }
    $associations = @(
        foreach ($e in @('itb', 'ub', 'fit')) { @{ Extension = $e; ProgId = "ItbEditor.Net$major.Fit"; Default = $true } }
        foreach ($e in @('dtb', 'dtbo')) { @{ Extension = $e; ProgId = "ItbEditor.Net$major.Dtb"; Default = $true } }
        foreach ($e in @('dts', 'dtsi', 'dtso')) { @{ Extension = $e; ProgId = "ItbEditor.Net$major.Dts"; Default = $false } }
        @{ Extension = 'its'; ProgId = "ItbEditor.Net$major.Its"; Default = $false }
    )
} finally {
    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($database)
    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($installer)
}

# Default value of a registry key, or $null (StrictMode forbids reading a missing '(default)' property).
function Get-RegistryDefault([string]$Path) {
    $key = Get-Item -LiteralPath $Path -ErrorAction SilentlyContinue
    if ($null -eq $key) { return $null }
    return $key.GetValue('')
}
function Invoke-Msi([string[]]$Arguments) {
    $process = Start-Process msiexec.exe -ArgumentList $Arguments -Wait -PassThru
    if ($process.ExitCode -notin @(0, 3010)) { throw "msiexec failed with exit code $($process.ExitCode). See $logs." }
}
# Folders of the machine PATH as stored in the registry (what new processes get).
function Get-MachinePath {
    $value = (Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager\Environment' -Name Path).Path
    return @($value -split ';' | Where-Object { $_ } | ForEach-Object { $_.TrimEnd('\') })
}
$hasCli = Test-Path -LiteralPath (Join-Path $publish 'itbeditor-cli.exe') -PathType Leaf
$shortcutPath = $null
$desktopShortcutPath = $null
try {
    Invoke-Msi @('/i', "`"$msi`"", '/qn', '/norestart', "INSTALLFOLDER=`"$install`"", '/L*v', "`"$logs/install.log`"")
    $sourceFiles = @(Get-ChildItem -LiteralPath $publish -File -Recurse)
    $installedFiles = @(Get-ChildItem -LiteralPath $install -File -Recurse)
    if ($sourceFiles.Count -ne $installedFiles.Count) { throw 'Installed file count does not match the publish directory.' }
    foreach ($file in $sourceFiles) {
        $relative = [IO.Path]::GetRelativePath($publish, $file.FullName)
        $destination = Join-Path $install $relative
        if (-not (Test-Path -LiteralPath $destination -PathType Leaf)) { throw "Missing installed file: $relative" }
        if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath $destination).Hash) {
            throw "Installed file hash mismatch: $relative"
        }
    }
    Write-Host "MSI installation verified: $($sourceFiles.Count) files, SHA-256 matches; custom path with spaces."
    $exe = Join-Path $install 'ItbEditor.exe'
    $expectedCommand = "`"$exe`" `"%1`""
    foreach ($assoc in $associations) {
        $classes = "HKLM:\SOFTWARE\Classes"
        $command = Get-RegistryDefault "$classes\$($assoc.ProgId)\shell\open\command"
        if ($command -ne $expectedCommand) { throw "Open command of $($assoc.ProgId) is '$command', expected '$expectedCommand'." }
        $icon = Get-RegistryDefault "$classes\$($assoc.ProgId)\DefaultIcon"
        if ($icon -ne "$exe,0") { throw "Icon of $($assoc.ProgId) is '$icon'." }
        $openWith = Get-Item -LiteralPath "$classes\.$($assoc.Extension)\OpenWithProgids" -ErrorAction Stop
        if ($openWith.GetValueNames() -notcontains $assoc.ProgId) { throw ".$($assoc.Extension) does not offer $($assoc.ProgId) in 'Open with'." }
        $default = Get-RegistryDefault "$classes\.$($assoc.Extension)"
        if ($assoc.Default -and $default -ne $assoc.ProgId) { throw ".$($assoc.Extension) is not opened by $($assoc.ProgId) by default (found '$default')." }
        if (-not $assoc.Default -and $default -eq $assoc.ProgId) { throw ".$($assoc.Extension) must keep its default program; the MSI only adds 'Open with'." }
    }
    Write-Host "File associations verified: $(@($associations | ForEach-Object { '.' + $_.Extension }) -join ', ')."
    if ($hasCli) {
        $paths = @(Get-MachinePath)
        if ($paths -notcontains $install.TrimEnd('\')) { throw "The installation folder is not on the system PATH: $($paths -join ';')" }
        $cliExe = Join-Path $install 'itbeditor-cli.exe'
        $cliVersion = & $cliExe --version
        if ($LASTEXITCODE -ne 0 -or "$cliVersion" -notmatch '^itbeditor-cli \d+\.\d+\.\d+') { throw "itbeditor-cli --version failed: $cliVersion" }
        $dtb = Join-Path $logs 'cli-test.dtb'
        $dts = Join-Path $logs 'cli-test.dts'
        Set-Content -LiteralPath $dts -Value "/dts-v1/;`n/ { model = `"msi`"; node@1 { reg = <1>; }; };" -Encoding ascii
        & $cliExe compile $dts -o $dtb | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'itbeditor-cli could not compile a test source.' }
        $info = & $cliExe info $dtb
        if ($LASTEXITCODE -ne 0 -or "$info" -notmatch 'Model:\s+msi') { throw "itbeditor-cli info gave: $info" }
        Write-Host "Command line tool verified: $cliVersion on the system PATH, compile and info work."
    }
    foreach ($folder in @([Environment]::GetFolderPath('CommonPrograms'), [Environment]::GetFolderPath('Programs'))) {
        $candidate = Join-Path $folder "$productName/$productName.lnk"
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { $shortcutPath = $candidate; break }
    }
    if (-not $shortcutPath) { throw 'The installed Start menu shortcut is missing.' }
    foreach ($folder in @([Environment]::GetFolderPath('CommonDesktopDirectory'), [Environment]::GetFolderPath('Desktop'))) {
        $candidate = Join-Path $folder "$productName.lnk"
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { $desktopShortcutPath = $candidate; break }
    }
    if (-not $desktopShortcutPath) { throw 'The installed Desktop shortcut is missing.' }
    $shell = New-Object -ComObject WScript.Shell
    try {
        foreach ($sInfo in @(
            @{ Path = $shortcutPath; Name = 'Start menu shortcut' },
            @{ Path = $desktopShortcutPath; Name = 'Desktop shortcut' }
        )) {
            $shortcut = $shell.CreateShortcut($sInfo.Path)
            try {
                if ($shortcut.TargetPath -ne (Join-Path $install 'ItbEditor.exe')) { throw "Incorrect $($sInfo.Name) target." }
                if ($shortcut.WorkingDirectory.TrimEnd('\') -ne $install.TrimEnd('\')) { throw "Incorrect $($sInfo.Name) working directory." }
                if ($shortcut.IconLocation -notmatch '^(.*),\s*0$') { throw "The $($sInfo.Name) does not use an explicit icon at index zero." }
                $iconPath = $Matches[1].Trim('"')
                if (-not (Test-Path -LiteralPath $iconPath -PathType Leaf)) { throw "$($sInfo.Name) icon file missing: $iconPath" }
                $iconBytes = [IO.File]::ReadAllBytes($iconPath)
                if ($iconBytes.Length -lt 6 -or [BitConverter]::ToUInt16($iconBytes, 0) -ne 0 -or [BitConverter]::ToUInt16($iconBytes, 2) -ne 1 -or [BitConverter]::ToUInt16($iconBytes, 4) -eq 0) {
                    throw "The Windows Installer icon cache does not contain valid ICO data for $($sInfo.Name)."
                }
                Write-Host "$($sInfo.Name) verified: target, working directory and valid cached ICO ($($shortcut.IconLocation))."
            } finally {
                [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shortcut)
            }
        }
    } finally {
        [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell)
    }
} finally {
    Invoke-Msi @('/x', "`"$msi`"", '/qn', '/norestart', '/L*v', "`"$logs/uninstall.log`"")
}
if (Test-Path -LiteralPath $install) { throw 'Installation directory remains after uninstall.' }
if ($shortcutPath -and (Test-Path -LiteralPath $shortcutPath)) { throw 'Start menu shortcut remains after uninstall.' }
if ($desktopShortcutPath -and (Test-Path -LiteralPath $desktopShortcutPath)) { throw 'Desktop shortcut remains after uninstall.' }
foreach ($assoc in $associations) {
    if (Test-Path -LiteralPath "HKLM:\SOFTWARE\Classes\$($assoc.ProgId)") { throw "$($assoc.ProgId) remains after uninstall." }
    $openWith = Get-Item -LiteralPath "HKLM:\SOFTWARE\Classes\.$($assoc.Extension)\OpenWithProgids" -ErrorAction SilentlyContinue
    if ($openWith -and $openWith.GetValueNames() -contains $assoc.ProgId) { throw ".$($assoc.Extension) still offers $($assoc.ProgId) after uninstall." }
    $default = Get-RegistryDefault "HKLM:\SOFTWARE\Classes\.$($assoc.Extension)"
    if ($default -eq $assoc.ProgId) { throw ".$($assoc.Extension) still points to $($assoc.ProgId) after uninstall." }
}
if ($hasCli -and (@(Get-MachinePath) -contains $install.TrimEnd('\'))) { throw 'The installation folder remains on the system PATH after uninstall.' }
Write-Host 'MSI uninstallation verified: application directory, shortcuts, file associations and PATH entry removed.'
