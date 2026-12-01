using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ItbEditor.Core.Dts;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Util;
using ItbEditor.Popups;
using ItbEditor.Services;

namespace ItbEditor.Views;

/// <summary>Row of the property grid.</summary>
public sealed class PropertyRow
{
    public required FdtProperty Property { get; init; }
    public string Name => Property.Name;
    public string Type => DtsDecompiler.GuessType(Property);
    public string Size => Property.Value.Length.ToString("N0");
    public string Preview { get; init; } = "";
}

/// <summary>Generic device tree editor: nodes, properties and raw values in DTS syntax.</summary>
public partial class TreeEditorView : UserControl
{
    private const int MaxEditableBytes = 64 * 1024;
    private const string DummyTag = "__dummy__";

    private bool _needsRefresh = true;
    private FdtNode? _selectedNode;
    private FdtProperty? _selectedProperty;

    private static DocumentState Doc => DocumentState.Current;

    public TreeEditorView()
    {
        InitializeComponent();
        Doc.DocumentReplaced += (_, _) =>
        {
            _selectedNode = null;
            Invalidate();
        };
        Doc.Modified += (_, src) =>
        {
            if (!ReferenceEquals(src, this)) Invalidate();
        };
    }

    private void Invalidate()
    {
        _needsRefresh = true;
        if (IsVisible) RefreshIfNeeded();
    }

    public void RefreshIfNeeded()
    {
        if (!_needsRefresh) return;
        _needsRefresh = false;
        Rebuild();
    }

    /// <summary>Selects (and reveals) a node of the current document.</summary>
    public void SelectNode(FdtNode node)
    {
        RefreshIfNeeded();
        _selectedNode = node;
        Rebuild();
    }

    // ------------------------------------------------------------------ tree building

    private void Rebuild()
    {
        var keep = _selectedNode;
        var tree = Doc.Fit?.Tree;
        EmptyState.Visibility = tree == null ? Visibility.Visible : Visibility.Collapsed;
        EditorRoot.Visibility = tree == null ? Visibility.Collapsed : Visibility.Visible;
        NodesTree.Items.Clear();
        if (tree == null)
        {
            ShowNode(null);
            return;
        }

        var rootItem = CreateItem(tree.Root);
        NodesTree.Items.Add(rootItem);
        rootItem.IsExpanded = true;

        if (keep != null && IsInTree(keep, tree.Root) && Reveal(keep) is { } item)
        {
            item.IsSelected = true;
            item.BringIntoView();
        }
        else
        {
            rootItem.IsSelected = true;
        }
    }

    private static bool IsInTree(FdtNode node, FdtNode root)
    {
        var n = node;
        while (n.Parent != null) n = n.Parent;
        return ReferenceEquals(n, root);
    }

    private TreeViewItem CreateItem(FdtNode node)
    {
        var item = new TreeViewItem { Header = NodeHeader(node), Tag = node };
        if (node.Children.Count > 0)
        {
            item.Items.Add(new TreeViewItem { Tag = DummyTag });
            item.Expanded += OnItemExpanded;
        }
        return item;
    }

    private static string NodeHeader(FdtNode node)
    {
        var name = node.IsRoot ? "/" : node.Name;
        if (node.Labels.Count > 0) name = string.Join(": ", node.Labels) + ": " + name;
        return name;
    }

    private void OnItemExpanded(object sender, RoutedEventArgs e)
    {
        if (sender is TreeViewItem item) Populate(item);
    }

    private void Populate(TreeViewItem item)
    {
        if (item.Items.Count == 1 && item.Items[0] is TreeViewItem { Tag: string } && item.Tag is FdtNode node)
        {
            item.Items.Clear();
            foreach (var c in node.Children) item.Items.Add(CreateItem(c));
        }
    }

    private TreeViewItem? Reveal(FdtNode node)
    {
        var chain = new Stack<FdtNode>();
        for (var n = node; n != null; n = n.Parent) chain.Push(n);
        ItemsControl parent = NodesTree;
        TreeViewItem? current = null;
        foreach (var n in chain)
        {
            current = parent.Items.OfType<TreeViewItem>().FirstOrDefault(i => ReferenceEquals(i.Tag, n));
            if (current == null) return null;
            Populate(current);
            current.IsExpanded = true;
            parent = current;
        }
        return current;
    }

    // ------------------------------------------------------------------ selection

    private void OnNodeSelected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        var node = (NodesTree.SelectedItem as TreeViewItem)?.Tag as FdtNode;
        ShowNode(node);
    }

    private void ShowNode(FdtNode? node, string? selectProperty = null)
    {
        _selectedNode = node;
        if (node == null)
        {
            NodePathText.Text = "";
            NodeInfoText.Text = "";
            PropsGrid.ItemsSource = null;
            return;
        }
        NodePathText.Text = node.Path;
        var info = Loc.F("Tree.NodeInfo", node.Properties.Count, node.Children.Count);
        if (node.Labels.Count > 0) info += "   " + Loc.T("Tree.Labels") + " " + string.Join(", ", node.Labels);
        if ((node.GetU32("phandle") ?? node.GetU32("linux,phandle")) is { } ph) info += $"   phandle 0x{ph:x}";
        NodeInfoText.Text = info;

        var rows = node.Properties.Select(p => new PropertyRow
        {
            Property = p,
            Preview = Preview(p),
        }).ToList();
        PropsGrid.ItemsSource = rows;
        var sel = selectProperty != null ? rows.FirstOrDefault(r => r.Name == selectProperty) : null;
        PropsGrid.SelectedItem = sel;
        if (sel == null) ClearEditor();
    }

    private static string Preview(FdtProperty p)
    {
        if (p.Value.Length > 256) return Loc.F("Tree.LargeValue", p.Value.Length.ToString("N0"));
        var s = DtsDecompiler.FormatValue(p);
        return s.Length > 200 ? s[..200] + " …" : s;
    }

    private void OnPropertySelected(object sender, SelectionChangedEventArgs e)
    {
        _selectedProperty = (PropsGrid.SelectedItem as PropertyRow)?.Property;
        if (_selectedProperty == null) return;
        PropNameBox.Text = _selectedProperty.Name;
        if (_selectedProperty.Value.Length > MaxEditableBytes)
        {
            PropValueBox.Text = Loc.F("Tree.TooLarge", _selectedProperty.Value.Length.ToString("N0"));
            PropValueBox.IsReadOnly = true;
        }
        else
        {
            PropValueBox.Text = DtsDecompiler.FormatValue(_selectedProperty);
            PropValueBox.IsReadOnly = false;
        }
    }

    private void ClearEditor()
    {
        _selectedProperty = null;
        PropNameBox.Text = "";
        PropValueBox.Text = "";
        PropValueBox.IsReadOnly = false;
    }

    private void Changed(string? selectProperty = null, bool rebuildTree = false)
    {
        Doc.MarkModified(this);
        if (rebuildTree) Rebuild();
        else if (_selectedNode != null) ShowNode(_selectedNode, selectProperty);
    }

    // ------------------------------------------------------------------ property actions

    private async void OnApplyProperty(object sender, RoutedEventArgs e)
    {
        var node = _selectedNode;
        if (node == null) return;
        var name = PropNameBox.Text.Trim();
        if (name.Length == 0)
        {
            await Dialogs.ErrorAsync(Loc.T("Msg.NameRequired"));
            return;
        }
        try
        {
            var existing = _selectedProperty;
            byte[]? value = null;
            bool valueEditable = existing == null || existing.Value.Length <= MaxEditableBytes;
            if (valueEditable)
                value = string.IsNullOrWhiteSpace(PropValueBox.Text) ? [] : DtsCompiler.ParsePropertyValue(PropValueBox.Text);

            var clash = node.GetProperty(name);
            if (clash != null && !ReferenceEquals(clash, existing))
            {
                if (!await Dialogs.ConfirmAsync(Loc.F("Msg.OverwriteProperty", name))) return;
            }

            if (existing != null)
            {
                if (clash != null && !ReferenceEquals(clash, existing)) node.Properties.Remove(clash);
                existing.Name = name;
                if (value != null) existing.Value = value;
            }
            else
            {
                node.SetProperty(name, value ?? []);
            }
            Changed(name);
            MainWindow.Instance?.SetStatus(Loc.F("Status.PropertySaved", name));
        }
        catch (FormatException ex)
        {
            await Dialogs.ErrorAsync(Loc.F("Msg.BadValue", ex.Message));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private void OnNewProperty(object sender, RoutedEventArgs e)
    {
        PropsGrid.SelectedItem = null;
        ClearEditor();
        PropNameBox.Focus();
    }

    private async void OnDeleteProperty(object sender, RoutedEventArgs e)
    {
        var node = _selectedNode;
        var prop = _selectedProperty;
        if (node == null || prop == null) return;
        if (!await Dialogs.ConfirmAsync(Loc.F("Msg.DeleteProperty", prop.Name), yes: Loc.T("Common.Delete"))) return;
        node.Properties.Remove(prop);
        Changed();
    }

    private async void OnImportValue(object sender, RoutedEventArgs e)
    {
        var node = _selectedNode;
        if (node == null) return;
        var name = PropNameBox.Text.Trim();
        if (name.Length == 0)
        {
            await Dialogs.ErrorAsync(Loc.T("Msg.NameRequired"));
            return;
        }
        var path = Dialogs.OpenFile("Dlg.ImportValue", Dialogs.AllFilter);
        if (path == null) return;
        try
        {
            node.SetProperty(name, File.ReadAllBytes(path));
            Changed(name);
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private async void OnExportValue(object sender, RoutedEventArgs e)
    {
        var prop = _selectedProperty;
        if (prop == null) return;
        var path = Dialogs.SaveFile("Dlg.ExportValue", prop.Name.Replace(',', '_') + ".bin", Dialogs.AllFilter);
        if (path == null) return;
        try
        {
            File.WriteAllBytes(path, prop.Value);
            MainWindow.Instance?.SetStatus(Loc.F("Status.Exported", path));
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private void OnHexValue(object sender, RoutedEventArgs e)
    {
        var prop = _selectedProperty;
        if (prop == null) return;
        new HexViewerWindow(prop.Name, prop.Value) { Owner = Window.GetWindow(this) }.Show();
    }

    // ------------------------------------------------------------------ node actions

    private static bool IsValidNodeName(string name) =>
        name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || ",._+-@#?*".Contains(c));

    private async void OnAddNode(object sender, RoutedEventArgs e)
    {
        var node = _selectedNode;
        if (node == null) return;
        var name = InputDialog.Ask(Window.GetWindow(this), Loc.T("Tree.AddNode"), Loc.T("Tree.NodeNamePrompt"), "new-node");
        if (name == null) return;
        if (!IsValidNodeName(name))
        {
            await Dialogs.ErrorAsync(Loc.F("Msg.BadNodeName", name));
            return;
        }
        try
        {
            var child = node.AddChild(new FdtNode(name));
            _selectedNode = child;
            Changed(rebuildTree: true);
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private async void OnRenameNode(object sender, RoutedEventArgs e)
    {
        var node = _selectedNode;
        if (node == null || node.IsRoot) return;
        var name = InputDialog.Ask(Window.GetWindow(this), Loc.T("Tree.RenameNode"), Loc.T("Tree.NodeNamePrompt"), node.Name);
        if (name == null || name == node.Name) return;
        if (!IsValidNodeName(name) || node.Parent!.GetChild(name) != null)
        {
            await Dialogs.ErrorAsync(Loc.F("Msg.BadNodeName", name));
            return;
        }
        // keep FIT configuration references consistent when renaming images
        var fit = Doc.Fit;
        if (fit != null && ReferenceEquals(node.Parent, fit.ImagesNode)) fit.RenameImage(node, name);
        else if (fit != null && ReferenceEquals(node.Parent, fit.ConfigurationsNode)) fit.RenameConfiguration(node, name);
        else node.Name = name;
        Changed(rebuildTree: true);
    }

    private async void OnDeleteNode(object sender, RoutedEventArgs e)
    {
        var node = _selectedNode;
        if (node == null || node.IsRoot) return;
        if (!await Dialogs.ConfirmAsync(Loc.F("Msg.DeleteNode", node.Path), yes: Loc.T("Common.Delete"))) return;
        var parent = node.Parent!;
        parent.RemoveChild(node);
        _selectedNode = parent;
        Changed(rebuildTree: true);
    }

    private async void OnDuplicateNode(object sender, RoutedEventArgs e)
    {
        var node = _selectedNode;
        if (node == null || node.IsRoot) return;
        var parent = node.Parent!;
        int i = 2;
        string name;
        do name = $"{node.BaseName}-copy{(i == 2 ? "" : i.ToString())}{(node.UnitAddress.Length > 0 ? "@" + node.UnitAddress : "")}";
        while (parent.GetChild(name) != null && i++ < 1000);
        try
        {
            var copy = node.Clone();
            copy.Name = name;
            copy.Labels.Clear();
            parent.AddChild(copy, parent.Children.IndexOf(node) + 1);
            _selectedNode = copy;
            Changed(rebuildTree: true);
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private void OnExpandAll(object sender, RoutedEventArgs e)
    {
        foreach (var item in NodesTree.Items.OfType<TreeViewItem>()) SetExpanded(item, true);
    }

    private void OnCollapseAll(object sender, RoutedEventArgs e)
    {
        foreach (var item in NodesTree.Items.OfType<TreeViewItem>())
        {
            SetExpanded(item, false);
            item.IsExpanded = true;
        }
    }

    private void SetExpanded(TreeViewItem item, bool expanded)
    {
        if (expanded) Populate(item);
        item.IsExpanded = expanded;
        foreach (var c in item.Items.OfType<TreeViewItem>())
            if (c.Tag is FdtNode) SetExpanded(c, expanded);
    }

    private async void OnOpenAsDts(object sender, RoutedEventArgs e)
    {
        var tree = Doc.Fit?.Tree;
        if (tree == null) return;
        try
        {
            var opts = new DtsDecompileOptions
            {
                // FIT data would make the text huge; a plain device tree is shown complete so it can be compiled back
                MaxInlineBytes = Doc.IsFit ? 64 * 1024 : 0,
                HeaderComments = Doc.IsFit ? [Loc.T("Tree.DtsViewNote")] : [],
            };
            MainWindow.Instance?.DtsPage.OpenText(DtsDecompiler.Decompile(tree, opts), null);
            MainWindow.Instance?.Navigate("Dts");
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private async void OnCheckTree(object sender, RoutedEventArgs e)
    {
        if (Doc.Fit is not { } fit) return;
        try
        {
            MainWindow.Instance?.FitPage.CommitPendingEdits();
            var report = DtsCheckReport.Build(fit, Doc.DisplayName); // fast, and Loc needs the UI thread
            DtsCheckReport.Show(Loc.T("Chk.Title"), report, this);
        }
        catch (Exception ex)
        {
            await Dialogs.ErrorAsync(ex);
        }
    }

    private void OnCompareWithFile(object sender, RoutedEventArgs e)
    {
        if (MainWindow.Instance is not { } window) return;
        window.ComparePage.CompareWithDocument();
        window.Navigate("Compare");
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        var tree = Doc.Fit?.Tree;
        var q = SearchBox.Text.Trim();
        if (tree == null || q.Length == 0) return;
        var all = tree.Root.DescendantsAndSelf().ToList();
        int start = _selectedNode != null ? all.IndexOf(_selectedNode) + 1 : 0;
        for (int k = 0; k < all.Count; k++)
        {
            var n = all[(start + k) % all.Count];
            bool match = n.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                         n.Labels.Any(l => l.Contains(q, StringComparison.OrdinalIgnoreCase)) ||
                         n.Properties.Any(p => p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                               (p.Value.Length < 4096 && DtsDecompiler.IsPrintableStringList(p.Value) &&
                                                p.AsString().Contains(q, StringComparison.OrdinalIgnoreCase)));
            if (!match) continue;
            if (Reveal(n) is { } item)
            {
                item.IsSelected = true;
                item.BringIntoView();
            }
            return;
        }
        MainWindow.Instance?.SetStatus(Loc.F("Status.NotFound", q));
    }
}
