using System.Text;
using ItbEditor.Core.Util;

namespace ItbEditor.Core.Fdt;

/// <summary>libfdt error a failed overlay application ends with.</summary>
public enum FdtOverlayError
{
    NotFound,
    BadOverlay,
    BadPhandle,
    NoPhandles,
    BadValue,
    BadPath,
    NoSpace,
}

public sealed class FdtOverlayException(FdtOverlayError error, string message) : Exception(message)
{
    public FdtOverlayError Error { get; } = error;
}

/// <summary>
/// Applies device tree overlays (.dtbo) to a base tree, like U-Boot's "fdt apply" and dtc's fdtoverlay.
/// A port of libfdt's fdt_overlay_apply() (scripts/dtc/libfdt/fdt_overlay.c in current U-Boot), including
/// the protection of phandles of existing base nodes. Node, path, alias and phandle lookups follow libfdt,
/// as does the order new properties and nodes get (in front of the existing ones).
/// </summary>
public static class FdtOverlay
{
    /// <summary>Applies the overlays in order to a copy of <paramref name="baseTree"/>; the inputs are not changed.</summary>
    /// <param name="preserveBasePhandles">
    /// True (default, current libfdt / U-Boot): a base node that already has a phandle keeps it. False reproduces
    /// libfdt up to 1.7.0 (dtc's fdtoverlay 1.7.0), where the overlay's phandle replaced it and broke references
    /// to that node elsewhere in the base.
    /// </param>
    public static FdtTree Apply(FdtTree baseTree, IEnumerable<FdtTree> overlays, bool preserveBasePhandles = true)
    {
        var result = baseTree.Clone();
        foreach (var overlay in overlays) ApplyInPlace(result, overlay, preserveBasePhandles);
        return result;
    }

    public static FdtTree Apply(FdtTree baseTree, FdtTree overlay) => Apply(baseTree, [overlay]);

    /// <summary>
    /// Applies one overlay to <paramref name="fdt"/>. The overlay is copied first. On failure
    /// <paramref name="fdt"/> may be partly modified (libfdt then invalidates the blob), so pass a copy.
    /// </summary>
    public static void ApplyInPlace(FdtTree fdt, FdtTree overlay, bool preserveBasePhandles = true)
    {
        var fdto = overlay.Clone();
        uint delta = FindMaxPhandle(fdt);
        AdjustLocalPhandles(fdto.Root, delta);
        UpdateLocalReferences(fdto, delta);
        FixupPhandles(fdt, fdto);
        if (preserveBasePhandles) PreventPhandleOverwrite(fdt, fdto);
        Merge(fdt, fdto);
        UpdateSymbols(fdt, fdto);
    }

    /// <summary>True if the tree is an overlay: it has __fixups__, __local_fixups__ or a fragment with __overlay__.</summary>
    public static bool IsOverlay(FdtTree tree) =>
        tree.Root.GetChild("__fixups__") != null || tree.Root.GetChild("__local_fixups__") != null
        || tree.Root.Children.Any(c => Subnode(c, "__overlay__") != null);

    private static FdtOverlayException Fail(FdtOverlayError e, string message) => new(e, message);

    // ------------------------------------------------------------------ libfdt lookups

    /// <summary>fdt_nodename_eq_(): "name" also matches "name@unit" when it has no unit address itself.</summary>
    private static bool NameEq(string nodeName, string name) =>
        nodeName.StartsWith(name, StringComparison.Ordinal)
        && (nodeName.Length == name.Length || (!name.Contains('@') && nodeName[name.Length] == '@'));

    /// <summary>fdt_subnode_offset(): the first child that matches.</summary>
    private static FdtNode? Subnode(FdtNode parent, string name) => parent.Children.FirstOrDefault(c => NameEq(c.Name, name));

    /// <summary>fdt_path_offset(): absolute path, or a path starting with an alias of /aliases.</summary>
    private static FdtNode? PathLookup(FdtTree tree, string path, out FdtOverlayError error)
    {
        error = FdtOverlayError.NotFound;
        var node = tree.Root;
        int p = 0;
        if (!path.StartsWith('/'))
        {
            int q = path.IndexOf('/');
            if (q < 0) q = path.Length;
            var alias = tree.Root.GetChild("aliases")?.GetProperty(path[..q]);
            if (alias == null)
            {
                error = FdtOverlayError.BadPath;
                return null;
            }
            node = PathLookup(tree, CString(alias.Value), out error);
            if (node == null) return null;
            p = q;
        }
        while (p < path.Length)
        {
            while (p < path.Length && path[p] == '/') p++;
            if (p == path.Length) return node;
            int q = path.IndexOf('/', p);
            if (q < 0) q = path.Length;
            node = Subnode(node, path[p..q]);
            if (node == null) return null;
            p = q;
        }
        return node;
    }

    /// <summary>fdt_get_phandle(): "phandle", else "linux,phandle", if 4 bytes long; 0 otherwise.</summary>
    private static uint GetPhandle(FdtNode node)
    {
        var p = node.GetProperty("phandle");
        if (p is not { Length: 4 })
        {
            p = node.GetProperty("linux,phandle");
            if (p is not { Length: 4 }) return 0;
        }
        return BigEndian.ReadU32(p.Value, 0);
    }

    private static uint FindMaxPhandle(FdtTree fdt)
    {
        uint max = 0;
        foreach (var n in fdt.Root.DescendantsAndSelf())
        {
            uint ph = GetPhandle(n);
            if (ph == uint.MaxValue) throw Fail(FdtOverlayError.BadPhandle, $"The base node {n.Path} has the invalid phandle 0xffffffff");
            if (ph > max) max = ph;
        }
        return max;
    }

    private static FdtNode? NodeByPhandle(FdtTree fdt, uint phandle) =>
        fdt.Root.DescendantsAndSelf().FirstOrDefault(n => GetPhandle(n) == phandle);

    private static string CString(byte[] value)
    {
        int end = Array.IndexOf(value, (byte)0);
        return Encoding.UTF8.GetString(value, 0, end < 0 ? value.Length : end);
    }

    /// <summary>fdt_overlay_target_offset(): "target" phandle, else "target-path".</summary>
    private static FdtNode? TargetNode(FdtTree fdt, FdtNode fragment, out FdtOverlayError error, out string? targetPath)
    {
        targetPath = null;
        error = FdtOverlayError.NotFound;
        uint phandle = 0;
        if (fragment.GetProperty("target") is { } t)
        {
            if (t.Length != 4 || BigEndian.ReadU32(t.Value, 0) == uint.MaxValue)
            {
                error = FdtOverlayError.BadPhandle;
                return null;
            }
            phandle = BigEndian.ReadU32(t.Value, 0);
        }
        if (phandle != 0) return NodeByPhandle(fdt, phandle);

        var path = fragment.GetProperty("target-path");
        if (path == null)
        {
            // a fragment with __overlay__ but no target at all
            error = FdtOverlayError.BadOverlay;
            return null;
        }
        targetPath = CString(path.Value);
        return PathLookup(fdt, targetPath, out error);
    }

    private static FdtNode RequireTarget(FdtTree fdt, FdtNode fragment, out string? targetPath)
    {
        var target = TargetNode(fdt, fragment, out var error, out targetPath);
        if (target != null) return target;
        var what = fragment.GetProperty("target") is { Length: 4 } t
            ? $"phandle 0x{BigEndian.ReadU32(t.Value, 0):x}"
            : targetPath != null ? $"path '{targetPath}'" : "no target";
        throw error switch
        {
            FdtOverlayError.BadOverlay => Fail(error, $"Fragment {fragment.Name} has neither 'target' nor 'target-path'"),
            FdtOverlayError.BadPhandle => Fail(error, $"Fragment {fragment.Name} has an invalid target (an unresolved reference?)"),
            FdtOverlayError.BadPath => Fail(error, $"Fragment {fragment.Name}: the alias of {what} does not exist in the base tree"),
            _ => Fail(error, $"Fragment {fragment.Name}: the target ({what}) does not exist in the base tree"),
        };
    }

    // ------------------------------------------------------------------ steps of fdt_overlay_apply()

    /// <summary>Increase all phandles of the overlay by the largest phandle of the base.</summary>
    private static void AdjustLocalPhandles(FdtNode node, uint delta)
    {
        AddOffset(node, "phandle", delta);
        AddOffset(node, "linux,phandle", delta);
        foreach (var c in node.Children) AdjustLocalPhandles(c, delta);

        static void AddOffset(FdtNode node, string name, uint delta)
        {
            var p = node.GetProperty(name);
            if (p == null) return;
            if (p.Length != 4) throw Fail(FdtOverlayError.BadPhandle, $"{node.Path}: '{name}' is not a single cell");
            uint v = BigEndian.ReadU32(p.Value, 0);
            if (v + delta < v || v + delta == uint.MaxValue) throw Fail(FdtOverlayError.NoPhandles, "The base and the overlay together use too many phandles");
            BigEndian.WriteU32(p.Value, 0, v + delta);
        }
    }

    /// <summary>Visits every location listed in /__local_fixups__ (cells holding phandles of the overlay itself).</summary>
    private static void ForEachLocalFixup(FdtTree fdto, Action<byte[], int> visit)
    {
        var fixups = PathLookup(fdto, "/__local_fixups__", out var error);
        if (fixups == null)
        {
            if (error == FdtOverlayError.NotFound) return;
            throw Fail(error, "Cannot read /__local_fixups__");
        }
        Walk(fdto.Root, fixups);

        void Walk(FdtNode tree, FdtNode fixup)
        {
            foreach (var fp in fixup.Properties)
            {
                if (fp.Length % 4 != 0) throw Fail(FdtOverlayError.BadOverlay, $"__local_fixups__ entry {fixup.Path}:{fp.Name} is not a list of cells");
                var tp = tree.GetProperty(fp.Name) ?? throw Fail(FdtOverlayError.BadOverlay, $"__local_fixups__ names {tree.Path}:{fp.Name}, which does not exist");
                for (int i = 0; i < fp.Length; i += 4)
                {
                    int offset = (int)BigEndian.ReadU32(fp.Value, i);
                    if (offset < 0 || offset + 4 > tp.Length) throw Fail(FdtOverlayError.BadOverlay, $"__local_fixups__ offset {offset} is outside of {tree.Path}:{fp.Name}");
                    visit(tp.Value, offset);
                }
            }
            foreach (var fc in fixup.Children)
            {
                var tc = Subnode(tree, fc.Name) ?? throw Fail(FdtOverlayError.BadOverlay, $"__local_fixups__ names the node {fc.Name} under {tree.Path}, which does not exist");
                Walk(tc, fc);
            }
        }
    }

    private static void UpdateLocalReferences(FdtTree fdto, uint delta) =>
        ForEachLocalFixup(fdto, (value, offset) => BigEndian.WriteU32(value, offset, BigEndian.ReadU32(value, offset) + delta));

    /// <summary>Resolve references to labels of the base (/__fixups__ of the overlay, /__symbols__ of the base).</summary>
    private static void FixupPhandles(FdtTree fdt, FdtTree fdto)
    {
        var fixups = PathLookup(fdto, "/__fixups__", out var error);
        if (fixups == null)
        {
            if (error == FdtOverlayError.NotFound) return;
            throw Fail(error, "Cannot read /__fixups__");
        }
        var symbols = PathLookup(fdt, "/__symbols__", out var symError);
        if (symbols == null && symError != FdtOverlayError.NotFound) throw Fail(symError, "Cannot read /__symbols__ of the base");

        foreach (var prop in fixups.Properties)
        {
            var label = prop.Name;
            if (symbols == null)
                throw Fail(FdtOverlayError.NotFound, $"The overlay refers to the label '{label}', but the base tree has no __symbols__ node (compile it with dtc -@)");
            var symbolPath = symbols.GetProperty(label)
                             ?? throw Fail(FdtOverlayError.NotFound, $"The overlay refers to the label '{label}', which the base tree does not have (not in its __symbols__)");
            var target = PathLookup(fdt, CString(symbolPath.Value), out var e)
                         ?? throw Fail(e, $"The label '{label}' points to {CString(symbolPath.Value)}, which does not exist in the base tree");
            uint phandle = GetPhandle(target);
            if (phandle == 0) throw Fail(FdtOverlayError.NotFound, $"The node of label '{label}' ({target.Path}) has no phandle");

            var value = prop.Value;
            int pos = 0, len = value.Length;
            do
            {
                int nul = Array.IndexOf(value, (byte)0, pos, Math.Max(0, len));
                if (nul < 0) throw Fail(FdtOverlayError.BadOverlay, $"__fixups__ entry '{label}' is not a string list");
                var entry = Encoding.UTF8.GetString(value, pos, nul - pos);
                len -= nul - pos + 1;
                pos = nul + 1;

                // "path:property:offset"
                int c1 = entry.IndexOf(':');
                if (c1 < 0 || c1 == entry.Length - 1) throw Fail(FdtOverlayError.BadOverlay, $"Malformed __fixups__ entry '{entry}'");
                int c2 = entry.IndexOf(':', c1 + 1);
                if (c2 < 0 || c2 == c1 + 1) throw Fail(FdtOverlayError.BadOverlay, $"Malformed __fixups__ entry '{entry}'");
                var digits = entry[(c2 + 1)..];
                if (digits.Length == 0 || !digits.All(char.IsAsciiDigit) || !int.TryParse(digits, out int offset))
                    throw Fail(FdtOverlayError.BadOverlay, $"Malformed __fixups__ entry '{entry}'");
                var path = entry[..c1];
                var name = entry[(c1 + 1)..c2];

                var node = PathLookup(fdto, path, out var pe);
                if (node == null)
                    throw Fail(pe == FdtOverlayError.NotFound ? FdtOverlayError.BadOverlay : pe, $"__fixups__ entry '{entry}': no node {path} in the overlay");
                var p = node.GetProperty(name) ?? throw Fail(FdtOverlayError.NotFound, $"__fixups__ entry '{entry}': no property {name}");
                if (offset + 4 > p.Length) throw Fail(FdtOverlayError.NoSpace, $"__fixups__ entry '{entry}' is outside of the property");
                BigEndian.WriteU32(p.Value, offset, phandle);
            } while (len > 0);
        }
    }

    /// <summary>
    /// Nodes that exist in the base and carry a phandle there keep it: the overlay's phandle for the same node
    /// and the overlay's references to it are changed to the base value (overlay_prevent_phandle_overwrite).
    /// </summary>
    private static void PreventPhandleOverwrite(FdtTree fdt, FdtTree fdto)
    {
        foreach (var fragment in fdto.Root.Children.ToList())
        {
            var overlay = Subnode(fragment, "__overlay__");
            if (overlay == null) continue;
            var target = TargetNode(fdt, fragment, out var error, out _);
            if (target == null)
            {
                if (error == FdtOverlayError.NotFound) continue; // new subtree: nothing to overwrite
                RequireTarget(fdt, fragment, out _); // throws with a message
            }
            Visit(target!, overlay);
        }

        void Visit(FdtNode baseNode, FdtNode ovNode)
        {
            uint fdtPhandle = GetPhandle(baseNode);
            uint fdtoPhandle = GetPhandle(ovNode);
            if (fdtPhandle != 0 && fdtoPhandle != 0)
            {
                foreach (var name in new[] { "phandle", "linux,phandle" })
                    if (ovNode.GetProperty(name) is { Length: 4 } p) BigEndian.WriteU32(p.Value, 0, fdtPhandle);
                ForEachLocalFixup(fdto, (value, offset) =>
                {
                    if (BigEndian.ReadU32(value, offset) == fdtoPhandle) BigEndian.WriteU32(value, offset, fdtPhandle);
                });
            }
            foreach (var oc in ovNode.Children)
            {
                var bc = Subnode(baseNode, oc.Name);
                if (bc != null) Visit(bc, oc);
            }
        }
    }

    private static void Merge(FdtTree fdt, FdtTree fdto)
    {
        foreach (var fragment in fdto.Root.Children)
        {
            var overlay = Subnode(fragment, "__overlay__");
            if (overlay == null) continue;
            ApplyNode(fdt, RequireTarget(fdt, fragment, out _), overlay);
        }
    }

    /// <summary>overlay_apply_node(): fdt_setprop for every property, fdt_add_subnode for every child.</summary>
    private static void ApplyNode(FdtTree fdt, FdtNode target, FdtNode node)
    {
        foreach (var prop in node.Properties)
        {
            var existing = target.GetProperty(prop.Name);
            if (existing != null) existing.Value = (byte[])prop.Value.Clone();
            else AddProperty(fdt, target, prop.Name, (byte[])prop.Value.Clone());
        }
        foreach (var sub in node.Children)
        {
            var child = Subnode(target, sub.Name) ?? target.AddChild(new FdtNode(sub.Name), 0);
            ApplyNode(fdt, child, sub);
        }
    }

    /// <summary>
    /// fdt_setprop() of a new property: libfdt puts it first in the node and appends its name to the strings
    /// block unless the block already holds it (also as the end of a longer name). Doing the same with the
    /// strings of a blob that was read keeps the written result byte-identical to libfdt's.
    /// </summary>
    private static void AddProperty(FdtTree fdt, FdtNode node, string name, byte[] value)
    {
        node.Properties.Insert(0, new FdtProperty(name, value));
        if (fdt.SourceStrings is not { } strings) return;
        var needle = BigEndian.CString(name);
        if (strings.AsSpan().IndexOf(needle) >= 0) return;
        fdt.SourceStrings = [.. strings, .. needle];
    }

    /// <summary>overlay_symbol_update(): labels of the overlay become labels of the base, pointing to the merged nodes.</summary>
    private static void UpdateSymbols(FdtTree fdt, FdtTree fdto)
    {
        var ovSym = Subnode(fdto.Root, "__symbols__");
        if (ovSym == null) return;
        var rootSym = Subnode(fdt.Root, "__symbols__") ?? fdt.Root.AddChild(new FdtNode("__symbols__"), 0);

        foreach (var prop in ovSym.Properties)
        {
            var v = prop.Value;
            if (v.Length < 1 || Array.IndexOf(v, (byte)0) != v.Length - 1)
                throw Fail(FdtOverlayError.BadValue, $"Overlay symbol '{prop.Name}' is not a string");
            var path = Encoding.UTF8.GetString(v, 0, v.Length - 1);
            if (!path.StartsWith('/')) throw Fail(FdtOverlayError.BadValue, $"Overlay symbol '{prop.Name}' is not an absolute path");
            int s = path.IndexOf('/', 1);
            if (s < 0) continue; // refers to something that does not end up in the target tree
            var fragName = path[1..s];
            var rest = path[s..];
            string rel;
            if (rest.Length >= 13 && rest.StartsWith("/__overlay__/", StringComparison.Ordinal)) rel = rest[13..];
            else if (rest == "/__overlay__") rel = "";
            else continue;

            var fragment = Subnode(fdto.Root, fragName) ?? throw Fail(FdtOverlayError.BadOverlay, $"Overlay symbol '{prop.Name}' names the missing fragment {fragName}");
            if (Subnode(fragment, "__overlay__") == null) throw Fail(FdtOverlayError.BadOverlay, $"Fragment {fragName} has no __overlay__ node");
            var target = RequireTarget(fdt, fragment, out var targetPath);
            var basePath = targetPath ?? target.Path;
            // a root target gives "/<rel>"; any other "<target>/<rel>" (with a trailing '/' when rel is empty, as libfdt)
            var value = basePath.Length > 1 ? $"{basePath}/{rel}" : $"/{rel}";
            var bytes = BigEndian.CString(value);
            var existing = rootSym.GetProperty(prop.Name);
            if (existing != null) existing.Value = bytes;
            else AddProperty(fdt, rootSym, prop.Name, bytes);
        }
    }
}
