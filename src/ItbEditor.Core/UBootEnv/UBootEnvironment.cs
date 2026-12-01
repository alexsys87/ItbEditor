using System.Text;
using ItbEditor.Core.Fit;

namespace ItbEditor.Core.UBootEnv;

/// <summary>One variable of a U-Boot environment.</summary>
public sealed class UBootEnvVariable(string name, string value)
{
    public string Name { get; set; } = name;
    public string Value { get; set; } = value;

    public override string ToString() => Name + "=" + Value;
}

/// <summary>One stored copy of the environment in the file (redundant environments have two).</summary>
public sealed record UBootEnvCopy(long Offset, byte Flags, uint StoredCrc, uint ComputedCrc)
{
    public bool CrcOk => StoredCrc == ComputedCrc;
}

/// <summary>Where and how to look for the environment; everything not given is detected.</summary>
public sealed class UBootEnvLoadOptions
{
    /// <summary>Start of the (first) copy in the file.</summary>
    public long Offset { get; init; }

    /// <summary>Size of one copy with its header (CONFIG_ENV_SIZE).</summary>
    public int? Size { get; init; }

    /// <summary>A flags byte after the CRC (CONFIG_SYS_REDUNDAND_ENVIRONMENT).</summary>
    public bool? Redundant { get; init; }

    /// <summary>CRC stored big-endian (mkenvimage -b); U-Boot stores it in the byte order of the CPU.</summary>
    public bool? BigEndian { get; init; }
}

/// <summary>
/// A U-Boot environment block as U-Boot, fw_printenv/fw_setenv and mkenvimage store it:
/// CRC32 of the data (4 bytes), a flags byte for redundant environments, then "name=value\0" entries
/// ended by an empty one, padded to the environment size.
/// </summary>
public sealed class UBootEnvironment
{
    public const int MinSize = 16;

    public List<UBootEnvVariable> Variables { get; } = [];

    /// <summary>Size of one copy including the header (CONFIG_ENV_SIZE).</summary>
    public int Size { get; set; } = 0x4000;

    public bool Redundant { get; set; }

    public bool BigEndian { get; set; }

    /// <summary>Filler after the data: 0x00 as U-Boot writes it, 0xFF as mkenvimage does by default.</summary>
    public byte PadByte { get; set; } = 0x00;

    /// <summary>Flags byte of a redundant environment written as a new image.</summary>
    public byte Flags { get; set; } = 1;

    /// <summary>The copies found in the file (empty for a new environment).</summary>
    public IReadOnlyList<UBootEnvCopy> Copies { get; private set; } = [];

    /// <summary>Index in <see cref="Copies"/> of the copy U-Boot would use.</summary>
    public int ActiveCopy { get; private set; }

    /// <summary>Whether the size and layout were found by a matching CRC (else they are a guess).</summary>
    public bool Detected { get; private set; }

    /// <summary>The whole file the environment came from: what lies around it is written back unchanged.</summary>
    public byte[]? Container { get; private set; }

    public List<string> Warnings { get; } = [];

    /// <summary>Text encoding of names and values: UTF-8, or Latin-1 when the data is not valid UTF-8.</summary>
    public Encoding TextEncoding { get; set; } = Utf8Strict;

    private static readonly Encoding Utf8Strict = new UTF8Encoding(false, true);

    private int _loadedSize;
    private bool _loadedRedundant, _loadedBigEndian;

    public int HeaderSize => Redundant ? 5 : 4;

    /// <summary>Bytes the variables take with their terminators and the final empty entry.</summary>
    public int UsedBytes => Variables.Sum(v => TextEncoding.GetByteCount(v.Name) + 1 + TextEncoding.GetByteCount(v.Value) + 1) + 1;

    /// <summary>Room for variables in one copy.</summary>
    public int DataSize => Size - HeaderSize;

    /// <summary>Whether saving keeps the file as it was around the environment (same size and layout).</summary>
    public bool KeepsContainer => Container != null && Size == _loadedSize && Redundant == _loadedRedundant && BigEndian == _loadedBigEndian;

    public string? Get(string name) => Variables.LastOrDefault(v => v.Name == name)?.Value;

    /// <summary>Sets (or adds at the end) a variable; an empty value deletes it, as in U-Boot.</summary>
    public void Set(string name, string? value)
    {
        CheckName(name);
        if (string.IsNullOrEmpty(value))
        {
            Variables.RemoveAll(v => v.Name == name);
            return;
        }
        var existing = Variables.FindAll(v => v.Name == name);
        if (existing.Count == 0) Variables.Add(new UBootEnvVariable(name, value));
        else
        {
            existing[^1].Value = value;
            foreach (var d in existing.Take(existing.Count - 1)) Variables.Remove(d);
        }
    }

    /// <summary>Sorts by name in byte order, as U-Boot (saveenv) and fw_setenv store the variables.</summary>
    public void Sort()
    {
        var sorted = Variables.OrderBy(v => TextEncoding.GetBytes(v.Name), ByteOrder.Instance).ToList();
        Variables.Clear();
        Variables.AddRange(sorted);
    }

    private sealed class ByteOrder : IComparer<byte[]>
    {
        public static readonly ByteOrder Instance = new();

        public int Compare(byte[]? x, byte[]? y) => x.AsSpan().SequenceCompareTo(y);
    }

    public static void CheckName(string name)
    {
        if (string.IsNullOrEmpty(name)) throw new FormatException("A variable needs a name");
        foreach (char c in name)
            if (c is '=' or '\0' or '\n' or '\r')
                throw new FormatException($"Variable name '{name.Replace("\n", "\\n")}' contains '{(c == '\0' ? "\\0" : c == '\n' ? "\\n" : c == '\r' ? "\\r" : c.ToString())}'");
    }

    // ------------------------------------------------------------------ reading

    /// <summary>
    /// Whether the data holds an environment whose CRC matches (at the start of the file, any size
    /// that is a multiple of 256 bytes).
    /// </summary>
    public static bool LooksLikeEnvironment(ReadOnlySpan<byte> data) => FindLayouts(data, 0, null, null, null).Count > 0;

    public static UBootEnvironment Load(byte[] data, UBootEnvLoadOptions? options = null)
    {
        options ??= new UBootEnvLoadOptions();
        if (options.Offset < 0 || options.Offset >= data.Length) throw new InvalidDataException($"Offset 0x{options.Offset:x} is outside the file ({data.Length} bytes)");
        if (options.Size is { } sz && (sz < MinSize || options.Offset + sz > data.Length))
            throw new InvalidDataException($"An environment of 0x{sz:x} bytes at 0x{options.Offset:x} does not fit in the file ({data.Length} bytes)");

        var env = new UBootEnvironment { Container = data };
        var layouts = FindLayouts(data, options.Offset, options.Size, options.Redundant, options.BigEndian);
        long offset = options.Offset;
        if (layouts.Count > 0)
        {
            var (size, redundant, bigEndian) = layouts[0];
            env.Size = size;
            env.Redundant = redundant;
            env.BigEndian = bigEndian;
            env.Detected = true;
        }
        else
        {
            // no CRC matches: show what is there and say so
            int rest = (int)Math.Min(int.MaxValue, data.Length - offset);
            env.Size = options.Size ?? rest;
            env.Redundant = options.Redundant ?? GuessRedundant(data, offset);
            env.BigEndian = options.BigEndian ?? false;
            if (env.Size < MinSize) throw new InvalidDataException("The file is too small for a U-Boot environment");
        }

        // the copies: a redundant environment keeps the second one right after the first in a dump of both
        var copies = new List<UBootEnvCopy> { env.ReadCopy(data, offset) };
        if (env.Redundant && offset + 2L * env.Size <= data.Length)
        {
            var second = env.ReadCopy(data, offset + env.Size);
            if (second.CrcOk) copies.Add(second);
        }
        env.Copies = copies;
        env.ActiveCopy = copies.Count == 2 ? ChooseActive(copies[0], copies[1]) : 0;
        if (!copies[env.ActiveCopy].CrcOk)
        {
            var c = copies[env.ActiveCopy];
            env.Warnings.Add($"CRC mismatch: stored 0x{c.StoredCrc:x8}, computed 0x{c.ComputedCrc:x8} (U-Boot would use its default environment)");
        }

        var active = copies[env.ActiveCopy];
        env.ParseData(data.AsSpan((int)(active.Offset + env.HeaderSize), env.DataSize), active.Offset + env.HeaderSize);
        env._loadedSize = env.Size;
        env._loadedRedundant = env.Redundant;
        env._loadedBigEndian = env.BigEndian;
        if (env.Redundant) env.Flags = active.Flags;
        return env;
    }

    /// <summary>Which copy U-Boot loads when both are valid (env_import_redundant).</summary>
    public static int ChooseActive(UBootEnvCopy first, UBootEnvCopy second)
    {
        if (first.CrcOk && !second.CrcOk) return 0;
        if (!first.CrcOk && second.CrcOk) return 1;
        byte f1 = first.Flags, f2 = second.Flags;
        if (f1 == 255 && f2 == 0) return 1;
        if (f2 == 255 && f1 == 0) return 0;
        return f2 > f1 ? 1 : 0;
    }

    private UBootEnvCopy ReadCopy(byte[] data, long offset)
    {
        uint stored = ReadCrc(data.AsSpan((int)offset, 4), BigEndian);
        byte flags = Redundant ? data[offset + 4] : (byte)0;
        uint computed = Crc32.Compute(data.AsSpan((int)(offset + HeaderSize), DataSize));
        return new UBootEnvCopy(offset, flags, stored, computed);
    }

    private static uint ReadCrc(ReadOnlySpan<byte> b, bool bigEndian) =>
        bigEndian ? (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]) : (uint)(b[0] | b[1] << 8 | b[2] << 16 | b[3] << 24);

    /// <summary>
    /// Sizes (multiples of 256, or the given one) and layouts whose CRC matches, smallest first. One pass
    /// of a running CRC over the file for each layout.
    /// </summary>
    private static List<(int Size, bool Redundant, bool BigEndian)> FindLayouts(ReadOnlySpan<byte> data, long offset, int? size, bool? redundant, bool? bigEndian)
    {
        var found = new List<(int, bool, bool)>();
        long avail = data.Length - offset;
        if (avail < MinSize) return found;
        var layouts = redundant is { } r ? new[] { r } : new[] { false, true };
        foreach (bool red in layouts)
        {
            int hdr = red ? 5 : 4;
            uint le = ReadCrc(data.Slice((int)offset, 4), false), be = ReadCrc(data.Slice((int)offset, 4), true);
            bool tryLe = bigEndian != true, tryBe = bigEndian != false;
            if (size is { } s)
            {
                if (s < MinSize || s > avail) continue;
                uint crc = Crc32.Compute(data.Slice((int)offset + hdr, s - hdr));
                if (tryLe && crc == le) found.Add((s, red, false));
                else if (tryBe && crc == be) found.Add((s, red, true));
                continue;
            }
            uint running = 0;
            long pos = offset + hdr;
            for (long end = offset + 256; end <= data.Length; end += 256)
            {
                running = Crc32.Compute(data.Slice((int)pos, (int)(end - pos)), running);
                pos = end;
                if (tryLe && running == le) found.Add(((int)(end - offset), red, false));
                else if (tryBe && running == be) found.Add(((int)(end - offset), red, true));
            }
        }
        return found.OrderBy(f => f.Item1).ToList();
    }

    private static bool GuessRedundant(byte[] data, long offset)
    {
        if (data.Length - offset < 6) return false;
        byte flag = data[offset + 4];
        return flag is 0x00 or 0x01 or 0xFF && IsNameStart(data[offset + 5]);
    }

    private static bool IsNameStart(byte b) => b > 0x20 && b < 0x7F && b != '=';

    private void ParseData(ReadOnlySpan<byte> data, long fileOffset)
    {
        // where the entries end: the first empty entry
        int end = 0;
        while (end < data.Length)
        {
            if (data[end] == 0) break;
            int z = data[end..].IndexOf((byte)0);
            if (z < 0)
            {
                Warnings.Add($"The last variable at 0x{fileOffset + end:x} is not terminated");
                end = data.Length;
                break;
            }
            end += z + 1;
        }
        var bytes = data[..end];
        try
        {
            Utf8Strict.GetCharCount(bytes);
            TextEncoding = Utf8Strict;
        }
        catch (DecoderFallbackException)
        {
            TextEncoding = Encoding.Latin1;
            Warnings.Add("The variables are not valid UTF-8: they are shown and written byte for byte as Latin-1");
        }

        int start = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (start < bytes.Length)
        {
            int z = bytes[start..].IndexOf((byte)0);
            int len = z < 0 ? bytes.Length - start : z;
            var entry = TextEncoding.GetString(bytes.Slice(start, len));
            int eq = entry.IndexOf('=');
            if (eq <= 0)
                Warnings.Add($"Entry at 0x{fileOffset + start:x} has no name=value form and is left out (U-Boot ignores it too): \"{Shorten(entry)}\"");
            else
            {
                var name = entry[..eq];
                if (!seen.Add(name)) Warnings.Add($"Variable \"{name}\" is stored more than once; U-Boot keeps the last value");
                Variables.Add(new UBootEnvVariable(name, entry[(eq + 1)..]));
            }
            start += len + 1;
        }

        // filler after the data: keep what the file used
        var tail = data[Math.Min(data.Length, end + 1)..];
        if (tail.Length > 0) PadByte = tail.IndexOfAnyExcept((byte)0xFF) < 0 ? (byte)0xFF : (byte)0x00;
    }

    private static string Shorten(string s) => s.Length > 40 ? s[..40] + "…" : s;

    // ------------------------------------------------------------------ writing

    /// <summary>The data area of one copy (entries, terminator, filler).</summary>
    public byte[] BuildData()
    {
        if (Size < MinSize) throw new InvalidOperationException($"The environment size 0x{Size:x} is too small");
        var data = new byte[DataSize];
        Array.Fill(data, PadByte);
        int pos = 0;
        foreach (var v in Variables)
        {
            CheckName(v.Name);
            if (v.Value.Contains('\0')) throw new FormatException($"The value of \"{v.Name}\" contains a zero character");
            var entry = TextEncoding.GetBytes(v.Name + "=" + v.Value);
            if (pos + entry.Length + 2 > data.Length)
                throw new InvalidOperationException($"The variables need {UsedBytes} bytes but the environment holds {DataSize} (size 0x{Size:x} less the {HeaderSize}-byte header)");
            entry.CopyTo(data, pos);
            pos += entry.Length;
            data[pos++] = 0;
        }
        data[pos] = 0; // the empty entry that ends the list
        return data;
    }

    /// <summary>One complete copy: CRC, flags (redundant) and data.</summary>
    public byte[] BuildCopy(byte flags)
    {
        var data = BuildData();
        var copy = new byte[Size];
        uint crc = Crc32.Compute(data);
        if (BigEndian)
        {
            copy[0] = (byte)(crc >> 24);
            copy[1] = (byte)(crc >> 16);
            copy[2] = (byte)(crc >> 8);
            copy[3] = (byte)crc;
        }
        else
        {
            copy[0] = (byte)crc;
            copy[1] = (byte)(crc >> 8);
            copy[2] = (byte)(crc >> 16);
            copy[3] = (byte)(crc >> 24);
        }
        if (Redundant) copy[4] = flags;
        data.CopyTo(copy, HeaderSize);
        return copy;
    }

    /// <summary>
    /// The file to save. With the size and layout it was loaded with, the file is kept around the
    /// environment. A dump with two redundant copies gets the new data in the copy U-Boot does not use,
    /// with the flags counted on (as fw_setenv does), so the old one stays as the fallback; with
    /// <paramref name="bothCopies"/> both copies are written. Otherwise the result is one new copy.
    /// </summary>
    public byte[] Save(bool bothCopies = false)
    {
        if (!KeepsContainer)
            return BuildCopy(Flags);
        var file = (byte[])Container!.Clone();
        if (Copies.Count == 2)
        {
            int target = 1 - ActiveCopy;
            byte flags = unchecked((byte)(Copies[ActiveCopy].Flags + 1));
            var copy = BuildCopy(flags);
            copy.CopyTo(file, Copies[target].Offset);
            if (bothCopies) copy.CopyTo(file, Copies[ActiveCopy].Offset);
        }
        else
        {
            BuildCopy(Redundant ? Copies[0].Flags : (byte)0).CopyTo(file, Copies[0].Offset);
        }
        return file;
    }

    /// <summary>Takes the saved bytes as the new state (copies, active copy, container).</summary>
    public static UBootEnvironment Reload(byte[] saved, UBootEnvironment from) =>
        Load(saved, new UBootEnvLoadOptions
        {
            Offset = from.KeepsContainer ? from.Copies[0].Offset : 0,
            Size = from.Size,
            Redundant = from.Redundant,
            BigEndian = from.BigEndian,
        });

    // ------------------------------------------------------------------ text form

    /// <summary>
    /// The text form read by mkenvimage and "env import -t": one "name=value" per line, a newline inside a
    /// value written as a backslash at the end of the line.
    /// </summary>
    public string ToText()
    {
        var sb = new StringBuilder();
        foreach (var v in Variables)
            sb.Append(v.Name).Append('=').Append(v.Value.Replace("\n", "\\\n")).Append('\n');
        return sb.ToString();
    }

    /// <summary>
    /// Reads the mkenvimage text form: "name=value" lines, '#' comments at the start of a line, empty lines
    /// skipped, "\" before a line end keeps the newline in the value. CR before LF is dropped.
    /// </summary>
    public static List<UBootEnvVariable> ParseText(string text)
    {
        text = text.Replace("\r\n", "\n");
        if (text.Length > 0 && text[0] == '﻿') text = text[1..];
        var list = new List<UBootEnvVariable>();
        var current = new StringBuilder();
        int line = 1, entryLine = 1;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            bool lineStart = i == 0 || text[i - 1] == '\n';
            if (c == '\n')
            {
                if (lineStart) { line++; entryLine = line; continue; } // empty line
                if (text[i - 1] == '\\')
                {
                    current[^1] = '\n'; // escaped newline: part of the value
                    line++;
                    continue;
                }
                Finish();
                line++;
                entryLine = line;
                continue;
            }
            if (lineStart && c == '#' && current.Length == 0)
            {
                while (i + 1 < text.Length && text[i + 1] != '\n') i++;
                if (i + 1 < text.Length)
                {
                    i++; // and its line end
                    line++;
                    entryLine = line;
                }
                continue;
            }
            current.Append(c);
        }
        if (current.Length > 0) Finish();
        return list;

        void Finish()
        {
            var entry = current.ToString();
            current.Clear();
            int eq = entry.IndexOf('=');
            if (eq <= 0) throw new FormatException($"Line {entryLine}: expected name=value, got \"{Shorten(entry)}\"");
            var name = entry[..eq];
            CheckName(name);
            list.Add(new UBootEnvVariable(name, entry[(eq + 1)..]));
        }
    }

    /// <summary>A new environment from variables (as mkenvimage builds one).</summary>
    public static UBootEnvironment Create(IEnumerable<UBootEnvVariable> variables, int size, bool redundant = false, bool bigEndian = false, byte padByte = 0xFF)
    {
        var env = new UBootEnvironment { Size = size, Redundant = redundant, BigEndian = bigEndian, PadByte = padByte };
        env.Variables.AddRange(variables);
        return env;
    }

    /// <summary>Several lines about the layout for an info panel or the command line.</summary>
    public string Describe()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"size:       0x{Size:x} ({Size} bytes), {(Redundant ? "redundant (CRC + flags)" : "single (CRC)")}, CRC {(BigEndian ? "big" : "little")}-endian{(Detected ? "" : " (not detected: no CRC matches)")}");
        sb.AppendLine($"variables:  {Variables.Count}, {UsedBytes} of {DataSize} bytes used ({Math.Max(0, DataSize - UsedBytes)} free)");
        for (int i = 0; i < Copies.Count; i++)
        {
            var c = Copies[i];
            sb.Append($"copy {i + 1}:     at 0x{c.Offset:x}, crc 0x{c.StoredCrc:x8} {(c.CrcOk ? "ok" : $"BAD (computed 0x{c.ComputedCrc:x8})")}");
            if (Redundant) sb.Append($", flags {c.Flags}");
            if (Copies.Count > 1 && i == ActiveCopy) sb.Append(", active");
            sb.AppendLine();
        }
        foreach (var w in Warnings) sb.AppendLine("warning:    " + w);
        return sb.ToString();
    }
}
