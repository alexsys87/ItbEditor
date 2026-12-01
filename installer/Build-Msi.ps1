# Builds a self-contained x64 MSI from a published ITB Editor directory (the single-file exe, and
# itbeditor-cli.exe when it is there: the install folder is then added to the system PATH).
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PublishDirectory,
    [Parameter(Mandatory)][ValidateSet('8', '10')][string]$DotNetMajor,
    [ValidatePattern('^\d+\.\d+\.\d+$')][string]$ProductVersion = '0.1.0',
    [string]$WixPath = 'wix',
    [string]$OutputPath
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$version = [version]$ProductVersion
if ($version.Major -gt 255 -or $version.Minor -gt 255 -or $version.Build -gt 65535) {
    throw 'MSI version limits: major/minor <= 255, build <= 65535.'
}
$publish = (Resolve-Path -LiteralPath $PublishDirectory).Path
if (-not (Test-Path -LiteralPath (Join-Path $publish 'ItbEditor.exe') -PathType Leaf)) {
    throw 'The publish directory must contain ItbEditor.exe.'
}
if (-not $OutputPath) { $OutputPath = "artifacts/ItbEditor-net$DotNetMajor-win-x64.msi" }
$output = [IO.Path]::GetFullPath($OutputPath)
$outputDirectory = Split-Path -Parent $output
New-Item -ItemType Directory -Force -Path $outputDirectory | Out-Null
$wxsPath = Join-Path $outputDirectory "ItbEditor-net$DotNetMajor.wxs"
$upgradeCodes = @{
    '8' = '{CAE8445F-C485-480A-996E-5C60D6D1E41A}'
    '10' = '{327CF203-1A82-4A30-85B0-83C079B7E89F}'
}
$ns = 'http://wixtoolset.org/schemas/v4/wxs'
$uiNs = 'http://wixtoolset.org/schemas/v4/wxs/ui'
$doc = [xml]"<Wix xmlns='$ns' xmlns:ui='$uiNs'/>"
function Add-Element($Parent, [string]$Name, [hashtable]$Attributes = @{}) {
    $node = $doc.CreateElement($Name, $ns)
    foreach ($key in $Attributes.Keys) { $node.SetAttribute($key, [string]$Attributes[$key]) }
    [void]$Parent.AppendChild($node)
    return $node
}
function Get-StableId([string]$Prefix, [string]$RelativePath) {
    $bytes = [Text.Encoding]::UTF8.GetBytes("net${DotNetMajor}/$($RelativePath.ToLowerInvariant())")
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
    return "$Prefix$hash"
}
$package = Add-Element $doc.DocumentElement 'Package' @{
    Name = "ITB Editor (.NET $DotNetMajor)"; Manufacturer = 'ITB Editor'; Version = $ProductVersion
    UpgradeCode = $upgradeCodes[$DotNetMajor]; Scope = 'perMachine'; Language = '1033'
}
# A pre-release and its final release share the MSI version (see release.yml): let one replace the other.
[void](Add-Element $package 'MajorUpgrade' @{
    DowngradeErrorMessage = 'A newer version of this ITB Editor variant is already installed.'; AllowSameVersionUpgrades = 'yes'
})
[void](Add-Element $package 'MediaTemplate' @{ EmbedCab = 'yes' })
[void](Add-Element $package 'Icon' @{ Id = 'ItbEditor.exe'; SourceFile = (Join-Path $PSScriptRoot '../src/ItbEditor/Assets/app.ico') })
[void](Add-Element $package 'Property' @{ Id = 'ARPPRODUCTICON'; Value = 'ItbEditor.exe' })
$wixUi = $doc.CreateElement('ui', 'WixUI', $uiNs)
$wixUi.SetAttribute('Id', 'WixUI_InstallDir')
$wixUi.SetAttribute('InstallDirectory', 'INSTALLFOLDER')
[void]$package.AppendChild($wixUi)
[void](Add-Element $package 'UIRef' @{ Id = 'WixUI_ErrorProgressText' })
# The repository has no product EULA. Skip WiX's placeholder license page.
# For NewDialog events Windows Installer uses the last matching event.
$ui = Add-Element $package 'UI'
[void](Add-Element $ui 'Publish' @{
    Dialog = 'WelcomeDlg'; Control = 'Next'; Event = 'NewDialog'; Value = 'InstallDirDlg'
    Order = '3'; Condition = 'NOT Installed'
})
[void](Add-Element $ui 'Publish' @{
    Dialog = 'InstallDirDlg'; Control = 'Back'; Event = 'NewDialog'; Value = 'WelcomeDlg'
    Order = '3'; Condition = '1'
})
$programFiles = Add-Element $package 'StandardDirectory' @{ Id = 'ProgramFiles64Folder' }
$install = Add-Element $programFiles 'Directory' @{ Id = 'INSTALLFOLDER'; Name = "ItbEditor-net$DotNetMajor" }
$menu = Add-Element $package 'StandardDirectory' @{ Id = 'ProgramMenuFolder' }
$appMenu = Add-Element $menu 'Directory' @{ Id = 'ApplicationProgramsFolder'; Name = "ITB Editor (.NET $DotNetMajor)" }
$desktop = Add-Element $package 'StandardDirectory' @{ Id = 'DesktopFolder' }
$feature = Add-Element $package 'Feature' @{ Id = 'MainFeature'; Title = 'ITB Editor'; Level = '1' }
$directories = @{ '' = $install }
function Get-DirectoryNode([string]$RelativePath) {
    if ($directories.ContainsKey($RelativePath)) { return $directories[$RelativePath] }
    $parentPath = [IO.Path]::GetDirectoryName($RelativePath)
    if (-not $parentPath) { $parentPath = '' }
    $parentNode = Get-DirectoryNode $parentPath
    $node = Add-Element $parentNode 'Directory' @{
        Id = (Get-StableId 'D' $RelativePath); Name = [IO.Path]::GetFileName($RelativePath)
    }
    $directories[$RelativePath] = $node
    return $node
}
# File types. Each .NET variant has its own ProgIds, so both variants can be installed side by side.
# Binary images become the default program (unless the user chose another one); sources such as .dts
# are usually edited in a text editor, so they only get an "Open with" entry and keep their default.
$fileTypes = @(
    @{ Name = 'Fit'; Description = 'U-Boot FIT image'; Extensions = @('itb', 'ub', 'fit'); Default = $true }
    @{ Name = 'Dtb'; Description = 'Device tree blob'; Extensions = @('dtb', 'dtbo'); Default = $true }
    @{ Name = 'Dts'; Description = 'Device tree source'; Extensions = @('dts', 'dtsi', 'dtso'); Default = $false }
    @{ Name = 'Its'; Description = 'U-Boot image tree source'; Extensions = @('its'); Default = $false }
)
function Add-Registry($Component, [string]$Key, [string]$Name, [string]$Value) {
    $attributes = @{ Root = 'HKLM'; Key = $Key; Type = 'string'; Value = $Value }
    if ($Name) { $attributes.Name = $Name }
    [void](Add-Element $Component 'RegistryValue' $attributes)
}
function Add-FileAssociations($Component, [string]$ExeFileId) {
    foreach ($type in $fileTypes) {
        $progId = "ItbEditor.Net$DotNetMajor.$($type.Name)"
        $classes = "Software\Classes\$progId"
        Add-Registry $Component $classes $null "$($type.Description) (ITB Editor, .NET $DotNetMajor)"
        Add-Registry $Component "$classes\DefaultIcon" $null "[#$ExeFileId],0"
        Add-Registry $Component "$classes\shell\open\command" $null "`"[#$ExeFileId]`" `"%1`""
        foreach ($extension in $type.Extensions) {
            Add-Registry $Component "Software\Classes\.$extension\OpenWithProgids" $progId ''
            if ($type.Default) { Add-Registry $Component "Software\Classes\.$extension" $null $progId }
        }
    }
}
foreach ($file in (Get-ChildItem -LiteralPath $publish -File -Recurse | Sort-Object FullName)) {
    $relative = [IO.Path]::GetRelativePath($publish, $file.FullName)
    $parentPath = [IO.Path]::GetDirectoryName($relative)
    if (-not $parentPath) { $parentPath = '' }
    $parentNode = Get-DirectoryNode $parentPath
    $componentId = Get-StableId 'C' $relative
    $component = Add-Element $parentNode 'Component' @{ Id = $componentId; Guid = '*'; Bitness = 'always64' }
    $fileId = Get-StableId 'F' $relative
    $fileNode = Add-Element $component 'File' @{
        Id = $fileId; Source = $file.FullName; KeyPath = 'yes'
    }
    if ($relative -eq 'ItbEditor.exe') { Add-FileAssociations $component $fileId }
    # The command line tool next to the application: its folder goes on the system PATH (removed on uninstall).
    if ($relative -eq 'itbeditor-cli.exe') {
        [void](Add-Element $component 'Environment' @{
            Id = 'PathCli'; Name = 'PATH'; Value = '[INSTALLFOLDER]'; Action = 'set'; Part = 'last'; System = 'yes'; Permanent = 'no'
        })
    }
    # The Start menu shortcut is authored below with an explicit exe target and icon index.
    [void](Add-Element $feature 'ComponentRef' @{ Id = $componentId })
}
$menuComponent = Add-Element $appMenu 'Component' @{ Id = 'MenuCleanup'; Guid = '*'; Bitness = 'always64' }
[void](Add-Element $menuComponent 'Shortcut' @{
    Id = 'StartMenuShortcut'; Name = "ITB Editor (.NET $DotNetMajor)"
    Target = '[INSTALLFOLDER]ItbEditor.exe'; WorkingDirectory = 'INSTALLFOLDER'
    Icon = 'ItbEditor.exe'; IconIndex = '0'; Advertise = 'no'
})
[void](Add-Element $menuComponent 'RemoveFolder' @{ Id = 'RemoveAppMenu'; On = 'uninstall' })
[void](Add-Element $menuComponent 'RegistryValue' @{
    Root = 'HKCU'; Key = "Software\ItbEditor\Installer\net$DotNetMajor"; Name = 'Installed'
    Type = 'integer'; Value = '1'; KeyPath = 'yes'
})
[void](Add-Element $feature 'ComponentRef' @{ Id = 'MenuCleanup' })
$desktopComponent = Add-Element $desktop 'Component' @{ Id = 'DesktopShortcutComponent'; Guid = '*'; Bitness = 'always64' }
[void](Add-Element $desktopComponent 'Shortcut' @{
    Id = 'DesktopShortcut'; Name = "ITB Editor (.NET $DotNetMajor)"
    Target = '[INSTALLFOLDER]ItbEditor.exe'; WorkingDirectory = 'INSTALLFOLDER'
    Icon = 'ItbEditor.exe'; IconIndex = '0'; Advertise = 'no'
})
[void](Add-Element $desktopComponent 'RegistryValue' @{
    Root = 'HKCU'; Key = "Software\ItbEditor\Installer\net$DotNetMajor"; Name = 'DesktopShortcutInstalled'
    Type = 'integer'; Value = '1'; KeyPath = 'yes'
})
[void](Add-Element $feature 'ComponentRef' @{ Id = 'DesktopShortcutComponent' })
$doc.Save($wxsPath)
& $WixPath build $wxsPath -arch x64 -ext WixToolset.UI.wixext -culture en-US -o $output
if ($LASTEXITCODE -ne 0) { throw "WiX build failed with exit code $LASTEXITCODE." }
if (-not (Test-Path -LiteralPath $output -PathType Leaf)) { throw 'WiX did not create an MSI.' }
Write-Host "Created $output"
