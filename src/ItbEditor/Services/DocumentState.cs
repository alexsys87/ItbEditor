using System.IO;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Fit;

namespace ItbEditor.Services;

/// <summary>The FIT / DTB document currently open in the editor (shared by the FIT and tree views).</summary>
public sealed class DocumentState
{
    public static DocumentState Current { get; } = new();

    public FitImage? Fit { get; private set; }
    public string? FilePath { get; private set; }
    public bool IsDirty { get; private set; }
    public FitSaveOptions SaveOptions { get; } = new();

    public bool HasDocument => Fit != null;
    public bool IsFit => Fit?.IsFit == true;

    /// <summary>Raised when a different document is opened, created or closed.</summary>
    public event EventHandler? DocumentReplaced;

    /// <summary>Raised when the content of the current document changes.</summary>
    public event EventHandler<object?>? Modified;

    public event EventHandler? DirtyChanged;

    public string DisplayName => FilePath != null ? Path.GetFileName(FilePath) : Loc.T("Doc.Untitled");

    public void Open(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var fit = FitImage.Load(bytes);
        Replace(fit, path);
        SaveOptions.Layout = fit.OriginalLayout;
        AppSettings.Current.AddRecent(path);
    }

    public void SetNew(FitImage fit, string? path = null)
    {
        Replace(fit, path);
        SaveOptions.Layout = fit.OriginalLayout;
        SetDirty(path == null);
    }

    public void Close() => Replace(null, null);

    private void Replace(FitImage? fit, string? path)
    {
        Fit = fit;
        FilePath = path;
        IsDirty = false;
        DocumentReplaced?.Invoke(this, EventArgs.Empty);
        DirtyChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Marks the document as modified. <paramref name="source"/> lets views skip their own refresh.</summary>
    public void MarkModified(object? source = null)
    {
        SetDirty(true);
        Modified?.Invoke(this, source);
    }

    private void SetDirty(bool dirty)
    {
        if (IsDirty == dirty) return;
        IsDirty = dirty;
        DirtyChanged?.Invoke(this, EventArgs.Empty);
    }

    public byte[] Serialize()
    {
        if (Fit == null) throw new InvalidOperationException("No document");
        if (!Fit.IsFit) return FdtBlob.Write(Fit.Tree);
        SaveOptions.UpdateHashes = AppSettings.Current.UpdateHashesOnSave;
        // changing the root timestamp alone invalidates configuration signatures
        SaveOptions.UpdateTimestamp = AppSettings.Current.UpdateTimestampOnSave && !Fit.HasSignatures;
        return Fit.Save(SaveOptions);
    }

    /// <summary>Records that the document was written to <paramref name="path"/> by other code (e.g. signing).</summary>
    public void CompleteSave(string path)
    {
        FilePath = path;
        AppSettings.Current.AddRecent(path);
        SetDirty(false);
        Modified?.Invoke(this, null);
        DirtyChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SaveTo(string path)
    {
        var bytes = Serialize();
        File.WriteAllBytes(path, bytes);
        FilePath = path;
        AppSettings.Current.AddRecent(path);
        SetDirty(false);
        Modified?.Invoke(this, null);
        DirtyChanged?.Invoke(this, EventArgs.Empty);
    }
}
