using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Fit;
using ItbEditor.Core.UBootEnv;
using ItbEditor.Core.UImage;
using ItbEditor.Popups;
using ItbEditor.Services;
using ItbEditor.Views;

namespace ItbEditor;

public partial class MainWindow
{
    private bool _closeConfirmed;

    public static MainWindow? Instance { get; private set; }

    public MainWindow()
    {
        Instance = this;
        InitializeComponent();
        NavList.SelectedIndex = 0;

        var doc = DocumentState.Current;
        doc.DocumentReplaced += (_, _) => UpdateDocumentInfo();
        doc.DirtyChanged += (_, _) => UpdateDocumentInfo();
        doc.Modified += (_, _) => UpdateDocumentInfo();
        Loc.LanguageChanged += (_, _) => UpdateDocumentInfo();
        UpdateDocumentInfo();
    }

    // ------------------------------------------------------------------ navigation / status

    public void Navigate(string page)
    {
        foreach (var item in NavList.Items.OfType<ListBoxItem>())
            if ((string)item.Tag == page)
            {
                NavList.SelectedItem = item;
                return;
            }
    }

    private void OnNavigate(object sender, SelectionChangedEventArgs e)
    {
        if (NavList.SelectedItem is not ListBoxItem item || FitPage == null) return;
        string tag = (string)item.Tag;
        FitPage.Visibility = tag == "Fit" ? Visibility.Visible : Visibility.Collapsed;
        TreePage.Visibility = tag == "Tree" ? Visibility.Visible : Visibility.Collapsed;
        DtsPage.Visibility = tag == "Dts" ? Visibility.Visible : Visibility.Collapsed;
        ComparePage.Visibility = tag == "Compare" ? Visibility.Visible : Visibility.Collapsed;
        OverlayPage.Visibility = tag == "Overlay" ? Visibility.Visible : Visibility.Collapsed;
        UImagePage.Visibility = tag == "UImage" ? Visibility.Visible : Visibility.Collapsed;
        EnvPage.Visibility = tag == "Env" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = tag == "Settings" ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "Tree") TreePage.RefreshIfNeeded();
        if (tag == "Dts") DtsPage.FocusEditor();
    }

    public void SetStatus(string text) => StatusText.Text = text;

    public void OpenCommand() => OnOpen(this, new RoutedEventArgs());

    public void NewCommand() => OnNew(this, new RoutedEventArgs());

    public void BuildFromItsCommand() => OnBuildFromIts(this, new RoutedEventArgs());

    private void UpdateDocumentInfo()
    {
        var doc = DocumentState.Current;
        bool has = doc.HasDocument;
        SaveButton.IsEnabled = has;
        SaveAsButton.IsEnabled = has;
        CloseButton.IsEnabled = has;
        ExportItsButton.IsEnabled = doc.IsFit;
        ExtractAllButton.IsEnabled = doc.IsFit;
        InfoButton.IsEnabled = has;

        string title = Loc.T("App.Title");
        if (has) title = $"{(doc.IsDirty ? "• " : "")}{doc.DisplayName} — {title}";
        Title = title;
        AppTitleBar.Title = title;

        if (has)
        {
            var kind = doc.IsFit ? Loc.T("Doc.KindFit") : Loc.T("Doc.KindDtb");
            DocInfoText.Text = $"{kind}  •  {Loc.F("Doc.ImagesCount", doc.Fit!.Images.Count)}  •  {doc.FilePath ?? Loc.T("Doc.Untitled")}";
        }
        else
        {
            DocInfoText.Text = Loc.T("Doc.None");
        }
    }

    // ------------------------------------------------------------------ open / save

    /// <summary>Opens any supported file: FIT/ITB/UB/DTB, legacy uImage, or DTS/ITS source.</summary>
    public async void OpenPath(string path)
    {
        try
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is ".dts" or ".dtsi" or ".its" or ".h")
            {
                DtsPage.OpenFile(path);
                Navigate("Dts");
                return;
            }

            byte[] head = new byte[64];
            using (var fs = File.OpenRead(path))
                _ = fs.Read(head, 0, head.Length);

            if (LegacyUImage.IsLegacy(head))
            {
                if (!await UImagePage.ConfirmDiscardAsync()) return;
                UImagePage.LoadFile(path);
                Navigate("UImage");
                return;
            }

            if (!FdtBlob.HasMagic(head))
            {
                // a U-Boot environment (uboot.env, a dump of the env partition): found by its CRC
                if (new FileInfo(path).Length <= 64 * 1024 * 1024 && UBootEnvironment.LooksLikeEnvironment(File.ReadAllBytes(path)))
                {
                    if (!await EnvPage.ConfirmDiscardAsync()) return;
                    EnvPage.LoadFile(path);
                    Navigate("Env");
                    return;
                }
                await Dialogs.ErrorAsync(Loc.F("Msg.UnknownFormat", Path.GetFileName(path)));
                return;
            }

            if (!await ConfirmDiscardAsync()) return;
            DocumentState.Current.Open(path);
            Navigate(DocumentState.Current.IsFit ? "Fit" : "Tree");
            SetStatus(Loc.F("Status.Opened", path));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(Loc.F("Msg.OpenFailed", Path.GetFileName(path), ex.Message));
        }
    }

    /// <summary>Asks to save unsaved changes. Returns false if the user cancelled.</summary>
    public async Task<bool> ConfirmDiscardAsync()
    {
        var doc = DocumentState.Current;
        if (!doc.HasDocument || !doc.IsDirty) return true;
        var answer = await Dialogs.AskSaveChangesAsync(doc.DisplayName);
        if (answer == null) return false;
        if (answer == true) return await SaveAsync(saveAs: false);
        return true;
    }

    private async Task<bool> SaveAsync(bool saveAs)
    {
        var doc = DocumentState.Current;
        if (!doc.HasDocument) return false;
        var path = doc.FilePath;
        if (saveAs || path == null)
        {
            var suggested = path ?? (doc.IsFit ? "image.itb" : "devicetree.dtb");
            path = Dialogs.SaveFile("Dlg.SaveImage", suggested, doc.IsFit ? Dialogs.FitFilter : Dialogs.DtbFilter, Dialogs.AllFilter);
            if (path == null) return false;
        }
        try
        {
            FitPage.CommitPendingEdits();
            if (doc.IsFit && doc.Fit!.HasSignatures && doc.IsDirty)
                SetStatus(Loc.T("Status.SignaturesInvalid"));
            doc.SaveTo(path);
            SetStatus(Loc.F("Status.Saved", path, new FileInfo(path).Length.ToString("N0")));
            return true;
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(Loc.F("Msg.SaveFailed", ex.Message));
            return false;
        }
    }

    private async void OnNew(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmDiscardAsync()) return;
        DocumentState.Current.SetNew(FitImage.CreateNew(Loc.T("Fit.DefaultDescription")));
        Navigate("Fit");
        SetStatus(Loc.T("Status.NewCreated"));
    }

    private void OnOpen(object sender, RoutedEventArgs e)
    {
        var path = Dialogs.OpenFile("Dlg.OpenImage", Dialogs.AnyOpenFilter, Dialogs.FitFilter, Dialogs.DtbFilter, Dialogs.UImageFilter, Dialogs.DtsFilter, Dialogs.EnvFilter, Dialogs.AllFilter);
        if (path != null) OpenPath(path);
    }

    private void OnRecent(object sender, RoutedEventArgs e)
    {
        RecentMenu.Items.Clear();
        foreach (var p in AppSettings.Current.RecentFiles)
        {
            var mi = new MenuItem { Header = p };
            mi.Click += (_, _) => OpenPath(p);
            RecentMenu.Items.Add(mi);
        }
        if (RecentMenu.Items.Count == 0)
            RecentMenu.Items.Add(new MenuItem { Header = Loc.T("Recent.Empty"), IsEnabled = false });
        RecentMenu.PlacementTarget = RecentButton;
        RecentMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        RecentMenu.IsOpen = true;
    }

    private async void OnSave(object sender, RoutedEventArgs e) => await SaveAsync(false);

    private async void OnSaveAs(object sender, RoutedEventArgs e) => await SaveAsync(true);

    private async void OnCloseDocument(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmDiscardAsync()) return;
        DocumentState.Current.Close();
        SetStatus(Loc.T("Status.Ready"));
    }

    // ------------------------------------------------------------------ ITS

    private async void OnBuildFromIts(object sender, RoutedEventArgs e)
    {
        var its = Dialogs.OpenFile("Dlg.OpenIts", Dialogs.ItsFilter, Dialogs.DtsFilter, Dialogs.AllFilter);
        if (its == null) return;
        string text;
        try
        {
            text = File.ReadAllText(its);
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(Loc.F("Msg.OpenFailed", Path.GetFileName(its), ex.Message));
            return;
        }
        await BuildItsAsync(text, its);
    }

    /// <summary>Compiles ITS source into an ITB file and opens the result.</summary>
    public async Task BuildItsAsync(string itsText, string itsPath)
    {
        try
        {
            var opts = FitPage.CurrentSaveOptions();
            opts.UpdateTimestamp = true;
            opts.UpdateHashes = true;
            var result = FitBuilder.Build(itsText, itsPath, opts, DtsEditorView.CreateCompileOptions(itsPath));
            if (!result.Success)
            {
                await DtsPage.ShowBuildErrorsAsync(itsPath, itsText, result.Diagnostics);
                Navigate("Dts");
                await Dialogs.ErrorAsync(Loc.T("Msg.ItsBuildFailed"));
                return;
            }

            var outPath = Dialogs.SaveFile("Dlg.SaveImage", Path.ChangeExtension(itsPath, ".itb"), Dialogs.FitFilter, Dialogs.AllFilter);
            if (outPath == null) return;
            if (!await ConfirmDiscardAsync()) return;
            File.WriteAllBytes(outPath, result.Blob!);
            DocumentState.Current.Open(outPath);
            Navigate("Fit");
            var warnings = result.Diagnostics.Count(d => d.Severity == Core.Dts.DtsSeverity.Warning);
            SetStatus(Loc.F("Status.Built", outPath, result.Blob!.Length.ToString("N0"), warnings));
            if (warnings > 0)
                await Dialogs.InfoAsync(string.Join("\n", result.Diagnostics.Select(d => d.ToString())), Loc.T("Msg.BuildWarnings"));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private async void OnExportIts(object sender, RoutedEventArgs e)
    {
        var doc = DocumentState.Current;
        if (!doc.IsFit) return;
        FitPage.CommitPendingEdits();
        var suggested = doc.FilePath != null ? Path.ChangeExtension(doc.FilePath, ".its") : "image.its";
        var path = Dialogs.SaveFile("Dlg.ExportIts", suggested, Dialogs.ItsFilter, Dialogs.AllFilter);
        if (path == null) return;
        try
        {
            var result = ItsExporter.Export(doc.Fit!, path, new ItsExportOptions
            {
                DataDirectory = AppSettings.Current.ExportDataDirectory,
                StripGeneratedValues = AppSettings.Current.ExportStripGenerated,
            });
            SetStatus(Loc.F("Status.ExportedIts", path, result.WrittenFiles.Count));
            if (await Dialogs.ConfirmAsync(Loc.F("Msg.ExportedItsOpen", result.WrittenFiles.Count), yes: Loc.T("Common.OpenInEditor")))
            {
                DtsPage.OpenFile(path);
                Navigate("Dts");
            }
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private async void OnExtractAll(object sender, RoutedEventArgs e)
    {
        var doc = DocumentState.Current;
        if (!doc.IsFit) return;
        var folder = Dialogs.PickFolder("Dlg.ExtractAll");
        if (folder == null) return;
        try
        {
            int n = 0;
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var img in doc.Fit!.Images)
            {
                if (!FitImage.HasData(img)) continue;
                File.WriteAllBytes(Path.Combine(folder, ItsExporter.SuggestUniqueFileName(img, usedNames)), FitImage.GetData(img));
                n++;
            }
            SetStatus(Loc.F("Status.ExtractedAll", n, folder));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private void OnInfo(object sender, RoutedEventArgs e)
    {
        var doc = DocumentState.Current;
        if (!doc.HasDocument) return;
        FitPage.CommitPendingEdits();
        string text;
        if (doc.IsFit)
        {
            var sb = new System.Text.StringBuilder(doc.Fit!.Describe());
            sb.AppendLine();
            sb.AppendLine(Loc.T("Info.HashCheck"));
            foreach (var h in doc.Fit.VerifyHashes())
                sb.AppendLine($"  {h.Image.Name}/{h.Node.Name}  {h.Algo,-12} {FitView.StatusText(h.Status)}");
            foreach (var b in doc.Fit.FindBrokenReferences())
                sb.AppendLine("  ! " + Loc.T("Info.BrokenRef") + " " + b);
            text = sb.ToString();
        }
        else
        {
            var t = doc.Fit!.Tree;
            text = $"{Loc.T("Doc.KindDtb")}\n{Loc.T("Info.Nodes")}: {t.Root.DescendantsAndSelf().Count()}\n" +
                   $"{Loc.T("Info.Properties")}: {t.Root.DescendantsAndSelf().Sum(n => n.Properties.Count)}\n" +
                   $"{Loc.T("Info.Reserved")}: {t.ReserveMap.Count}\nboot_cpuid_phys: {t.BootCpuId}\nversion: {t.Version}";
        }
        new TextReportWindow(Loc.T("Cmd.Info"), text) { Owner = this }.ShowDialog();
    }

    // ------------------------------------------------------------------ window events

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            OpenPath(files[0]);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DtsPage.Visibility == Visibility.Visible && DtsPage.HandleShortcut(e)) return;
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.O: OnOpen(this, e); e.Handled = true; break;
                case Key.S: OnSave(this, e); e.Handled = true; break;
                case Key.N: OnNew(this, e); e.Handled = true; break;
            }
        }
        else if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.S)
        {
            OnSaveAs(this, e);
            e.Handled = true;
        }
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closeConfirmed) return;
        if (!HasUnsavedChanges) return;
        e.Cancel = true;
        if (!await ConfirmDiscardAllAsync()) return;
        _closeConfirmed = true;
        await Dispatcher.InvokeAsync(Close);
    }

    private bool HasUnsavedChanges => DocumentState.Current.IsDirty || DtsPage.IsDirty || UImagePage.IsDirty || EnvPage.IsDirty;

    /// <summary>Asks about every unsaved document. Returns false if the user cancelled.</summary>
    private async Task<bool> ConfirmDiscardAllAsync() =>
        await ConfirmDiscardAsync() && await DtsPage.ConfirmDiscardAsync() && await UImagePage.ConfirmDiscardAsync() && await EnvPage.ConfirmDiscardAsync();

    // ------------------------------------------------------------------ updates

    /// <summary>Silent update check at startup; a found update is announced in the status bar.</summary>
    public async Task CheckForUpdatesOnStartupAsync()
    {
        var updates = UpdateService.Instance;
        await updates.CheckOnStartupAsync();
        if (updates.HasRelease && updates.LastCheck?.Latest is { } latest)
            SetStatus(Loc.F("Status.UpdateAvailable", latest.TagName));
    }

    /// <summary>Starts the downloaded installer and closes the program so it can be replaced.</summary>
    public async Task InstallUpdateAndExitAsync()
    {
        if (!await ConfirmDiscardAllAsync()) return;
        try
        {
            if (!UpdateService.Instance.StartInstaller()) return;
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
            return;
        }
        _closeConfirmed = true;
        Close();
    }
}
