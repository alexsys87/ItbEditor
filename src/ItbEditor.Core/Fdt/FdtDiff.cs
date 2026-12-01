using System.Security.Cryptography;
using System.Text;
using ItbEditor.Core.Dts;
using ItbEditor.Core.Util;

namespace ItbEditor.Core.Fdt;

public enum FdtDiffKind
{
    NodeAdded,
    NodeRemoved,
    PropertyAdded,
    PropertyRemoved,
    PropertyChanged,
    /// <summary>Header values: memory reservations, boot_cpuid_phys.</summary>
    HeaderChanged,
}

/// <summary>One difference between two device trees.</summary>
/// <param name="Path">Node path. Inside an embedded DTB of a FIT image it reads "/images/fdt-1/data:/soc/serial@0".</param>
/// <param name="Property">Property name, or null for node and header entries.</param>
/// <param name="LeftText">Value on the left side as DTS text (null when absent).</param>
/// <param name="RightText">Value on the right side as DTS text (null when absent).</param>
public sealed record FdtDiffEntry(FdtDiffKind Kind, string Path, string? Property, string? LeftText, string? RightText)
{
    public override string ToString()
    {
        var where = Property == null ? Path : $"{Path} : {Property}";
        return Kind switch
        {
            FdtDiffKind.NodeAdded => $"+ {where}",
            FdtDiffKind.NodeRemoved => $"- {where}",
            FdtDiffKind.PropertyAdded => $"+ {where} = {RightText}",
            FdtDiffKind.PropertyRemoved => $"- {where} = {LeftText}",
            _ => $"~ {where}: {LeftText}  →  {RightText}",
        };
    }
}

public sealed class FdtDiffOptions
{
    /// <summary>Skip "phandle" / "linux,phandle" (numbers differ between independently compiled trees).</summary>
    public bool IgnorePhandles { get; set; }

    /// <summary>Compare the embedded device trees of FIT "flat_dt" images node by node instead of as data.</summary>
    public bool ExpandEmbeddedDtbs { get; set; } = true;

    /// <summary>Values longer than this are shown as size and SHA-256 instead of their contents.</summary>
    public int MaxValueText { get; set; } = 512;
}

/// <summary>Structural comparison of two device trees (DTB, DTBO, FIT).</summary>
public static class FdtDiff
{
    public static List<FdtDiffEntry> Compare(FdtTree left, FdtTree right, FdtDiffOptions? options = null)
    {
        options ??= new FdtDiffOptions();
        var result = new List<FdtDiffEntry>();
        CompareTrees(left, right, "", options, result);
        return result;
    }

    private static void CompareTrees(FdtTree left, FdtTree right, string prefix, FdtDiffOptions o, List<FdtDiffEntry> result)
    {
        var lr = string.Join(", ", left.ReserveMap.Select(r => $"0x{r.Address:x} 0x{r.Size:x}"));
        var rr = string.Join(", ", right.ReserveMap.Select(r => $"0x{r.Address:x} 0x{r.Size:x}"));
        if (lr != rr) result.Add(new FdtDiffEntry(FdtDiffKind.HeaderChanged, prefix + "/", "/memreserve/", lr, rr));
        if (left.BootCpuId != right.BootCpuId)
            result.Add(new FdtDiffEntry(FdtDiffKind.HeaderChanged, prefix + "/", "boot_cpuid_phys", $"0x{left.BootCpuId:x}", $"0x{right.BootCpuId:x}"));
        CompareNodes(left.Root, right.Root, prefix, o, result);
    }

    private static string PathOf(string prefix, FdtNode n) => prefix + n.Path;

    private static void CompareNodes(FdtNode left, FdtNode right, string prefix, FdtDiffOptions o, List<FdtDiffEntry> result)
    {
        var path = PathOf(prefix, left);
        var rightProps = ByName(right.Properties, p => p.Name);
        foreach (var lp in left.Properties)
        {
            if (Ignored(lp, o)) continue;
            if (!rightProps.TryGetValue(lp.Name, out var rp))
            {
                result.Add(new FdtDiffEntry(FdtDiffKind.PropertyRemoved, path, lp.Name, Format(lp, o), null));
                continue;
            }
            if (lp.Value.AsSpan().SequenceEqual(rp.Value)) continue;
            if (o.ExpandEmbeddedDtbs && lp.Name == "data" && TryExpand(left, lp, right, rp, path, o, result)) continue;
            result.Add(new FdtDiffEntry(FdtDiffKind.PropertyChanged, path, lp.Name, Format(lp, o), Format(rp, o)));
        }
        var leftNames = new HashSet<string>(left.Properties.Select(p => p.Name), StringComparer.Ordinal);
        foreach (var rp in right.Properties)
            if (!leftNames.Contains(rp.Name) && !Ignored(rp, o))
                result.Add(new FdtDiffEntry(FdtDiffKind.PropertyAdded, path, rp.Name, null, Format(rp, o)));

        var rightChildren = ByName(right.Children, c => c.Name);
        foreach (var lc in left.Children)
        {
            if (rightChildren.TryGetValue(lc.Name, out var rc)) CompareNodes(lc, rc, prefix, o, result);
            else result.Add(new FdtDiffEntry(FdtDiffKind.NodeRemoved, PathOf(prefix, lc), null, Summary(lc), null));
        }
        var leftChildren = new HashSet<string>(left.Children.Select(c => c.Name), StringComparer.Ordinal);
        foreach (var rc in right.Children)
            if (!leftChildren.Contains(rc.Name))
                result.Add(new FdtDiffEntry(FdtDiffKind.NodeAdded, PathOf(prefix, rc), null, null, Summary(rc)));
    }

    /// <summary>Name lookup that tolerates duplicate names in a malformed blob (the first one wins).</summary>
    private static Dictionary<string, T> ByName<T>(IEnumerable<T> items, Func<T, string> name)
    {
        var d = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var item in items) d.TryAdd(name(item), item);
        return d;
    }

    private static bool Ignored(FdtProperty p, FdtDiffOptions o) =>
        o.IgnorePhandles && p.Name is "phandle" or "linux,phandle";

    /// <summary>Both sides are device trees stored in a FIT image node: compare them as trees.</summary>
    private static bool TryExpand(FdtNode leftNode, FdtProperty lp, FdtNode rightNode, FdtProperty rp, string path, FdtDiffOptions o, List<FdtDiffEntry> result)
    {
        var lt = TryReadEmbedded(leftNode, lp);
        var rt = TryReadEmbedded(rightNode, rp);
        if (lt == null || rt == null) return false;
        int before = result.Count;
        CompareTrees(lt, rt, path + "/data:", o, result);
        if (result.Count == before)
        {
            // the data differs only in ways a tree does not show (compression, string table order, padding)
            result.Add(new FdtDiffEntry(FdtDiffKind.PropertyChanged, path, lp.Name, Format(lp, o), Format(rp, o)));
        }
        return true;
    }

    private static FdtTree? TryReadEmbedded(FdtNode image, FdtProperty data)
    {
        if (image.GetString("type") is not ("flat_dt" or "fdt")) return null;
        try
        {
            var payload = Compression.Decompress(image.GetString("compression"), data.Value);
            return FdtBlob.HasMagic(payload) ? FdtBlob.Read(payload) : null;
        }
        catch (Exception ex) when (ex is FdtException or InvalidDataException or NotSupportedException or IOException)
        {
            return null;
        }
    }

    private static string Summary(FdtNode n)
    {
        int nodes = n.DescendantsAndSelf().Count();
        int props = n.DescendantsAndSelf().Sum(x => x.Properties.Count);
        return nodes == 1 ? $"{props} properties" : $"{nodes} nodes, {props} properties";
    }

    /// <summary>The value as DTS text, or its size and SHA-256 when it is long.</summary>
    public static string Format(FdtProperty p, FdtDiffOptions? options = null)
    {
        int max = (options ?? new FdtDiffOptions()).MaxValueText;
        if (p.Value.Length == 0) return "(empty)";
        if (p.Value.Length <= max)
        {
            var text = DtsDecompiler.FormatValue(p);
            if (text.Length <= max * 3) return text;
        }
        var hash = Convert.ToHexString(SHA256.HashData(p.Value)).ToLowerInvariant();
        return $"{p.Value.Length:N0} bytes, sha256 {hash[..16]}…";
    }

    /// <summary>Plain text report, one difference per line.</summary>
    public static string Report(IEnumerable<FdtDiffEntry> entries, string leftName, string rightName)
    {
        var list = entries.ToList();
        var sb = new StringBuilder();
        sb.AppendLine($"--- {leftName}");
        sb.AppendLine($"+++ {rightName}");
        foreach (var e in list) sb.AppendLine(e.ToString());
        sb.AppendLine(list.Count == 0 ? "No differences." : $"{list.Count} difference(s).");
        return sb.ToString();
    }
}
