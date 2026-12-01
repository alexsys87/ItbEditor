using System.Text;
using System.Windows;
using ItbEditor.Core.Dts;
using ItbEditor.Core.Fdt;
using ItbEditor.Core.Fit;
using ItbEditor.Popups;
using ItbEditor.Views;

namespace ItbEditor.Services;

/// <summary>Runs dtc's checks on device tree blobs and shows the findings as a report.</summary>
public static class DtsCheckReport
{
    /// <summary>The findings for one tree as text; the blob of an overlay skips unresolved references.</summary>
    public static (string Text, int Count) Check(FdtTree tree)
    {
        var findings = DtsChecks.Run(tree, DtsEditorView.CreateCheckOptions(), FdtOverlay.IsOverlay(tree));
        var sb = new StringBuilder();
        foreach (var f in findings) sb.AppendLine(f.ToString());
        return (sb.ToString(), findings.Count);
    }

    /// <summary>Checks a plain device tree, or the device tree images of a FIT image.</summary>
    public static string Build(FitImage doc, string name)
    {
        var sb = new StringBuilder();
        int total = 0;
        if (doc.IsFit)
        {
            var dtbs = doc.Images.Where(FitImage.IsDeviceTree).ToList();
            if (dtbs.Count == 0) return Loc.T("Chk.NoDtbInFit");
            foreach (var img in dtbs) total += Section(sb, img);
        }
        else
        {
            var (text, count) = Check(doc.Tree);
            sb.Append(text);
            total += count;
        }
        sb.AppendLine();
        sb.AppendLine(total == 0 ? Loc.F("Chk.NoProblems", name) : Loc.F("Chk.Summary", name, total));
        return sb.ToString();
    }

    /// <summary>Report of one flat_dt image of a FIT.</summary>
    public static string BuildForImage(FdtNode image)
    {
        var sb = new StringBuilder();
        int n = Section(sb, image);
        sb.AppendLine();
        sb.AppendLine(n == 0 ? Loc.F("Chk.NoProblems", image.Name) : Loc.F("Chk.Summary", image.Name, n));
        return sb.ToString();
    }

    private static int Section(StringBuilder sb, FdtNode image)
    {
        sb.AppendLine($"== {image.Name}");
        try
        {
            var payload = FitImage.GetPayload(image);
            if (!FdtBlob.HasMagic(payload))
            {
                sb.AppendLine(Loc.T("Chk.NotDtb"));
                return 0;
            }
            var (text, count) = Check(FdtBlob.Read(payload));
            sb.Append(count == 0 ? Loc.T("Chk.ImageOk") + "\n" : text);
            return count;
        }
        catch (Exception ex)
        {
            sb.AppendLine(ex.Message);
            return 0;
        }
    }

    public static void Show(string title, string report, DependencyObject owner) =>
        new TextReportWindow(title, report) { Owner = Window.GetWindow(owner) }.ShowDialog();
}
