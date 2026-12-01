using ItbEditor.Core.Fit;
using ItbEditor.Core.UBootEnv;
using Xunit;

namespace ItbEditor.Core.Tests;

public class UBootEnvTests
{
    private const string Text = "bootcmd=run boot\nmulti=a\\\nb\nbaudrate=115200\n";

    [Fact]
    public void Builds_what_mkenvimage_builds()
    {
        // headers of "mkenvimage -s 0x100" and "mkenvimage -s 0x100 -r -b -p 0" for the same text
        var vars = UBootEnvironment.ParseText(Text);
        var single = UBootEnvironment.Create(vars, 0x100).Save();
        Assert.Equal(0x100, single.Length);
        Assert.Equal(Convert.FromHexString("7e800eb6"), single[..4]);
        Assert.Equal("bootcmd=run boot\0multi=a\nb\0baudrate=115200\0\0"u8.ToArray(), single[4..48]);
        Assert.All(single[48..], b => Assert.Equal(0xFF, b));

        var red = UBootEnvironment.Create(vars, 0x100, redundant: true, bigEndian: true, padByte: 0).Save();
        Assert.Equal(Convert.FromHexString("35e2a15701"), red[..5]);
        Assert.All(red[49..], b => Assert.Equal(0, b));
    }

    [Fact]
    public void Detects_size_layout_and_byte_order()
    {
        var vars = UBootEnvironment.ParseText(Text);
        foreach (var (size, red, be) in new[] { (0x100, false, false), (0x2000, true, false), (0x1F000, false, true), (0x4000, true, true) })
        {
            var bytes = UBootEnvironment.Create(vars, size, red, be).Save();
            // a dump with more after the environment
            var dump = bytes.Concat(Enumerable.Repeat((byte)0x5A, 3000)).ToArray();
            var env = UBootEnvironment.Load(dump);
            Assert.True(env.Detected);
            Assert.Equal(size, env.Size);
            Assert.Equal(red, env.Redundant);
            Assert.Equal(be, env.BigEndian);
            Assert.Equal(0xFF, env.PadByte);
            Assert.Equal(["bootcmd", "multi", "baudrate"], env.Variables.Select(v => v.Name));
            Assert.Equal("a\nb", env.Get("multi"));
            Assert.Empty(env.Warnings);
            Assert.True(UBootEnvironment.LooksLikeEnvironment(dump));
            // saved unchanged: the same file
            Assert.Equal(dump, env.Save());
        }
        Assert.False(UBootEnvironment.LooksLikeEnvironment(new byte[4096]));
    }

    [Fact]
    public void Redundant_dump_writes_the_other_copy_like_fw_setenv()
    {
        var a = UBootEnvironment.Create(UBootEnvironment.ParseText("x=1\ny=2\n"), 0x400, redundant: true);
        a.Flags = 7;
        var b = UBootEnvironment.Create(UBootEnvironment.ParseText("x=old\n"), 0x400, redundant: true);
        b.Flags = 6;
        var tail = Enumerable.Range(0, 100).Select(i => (byte)i).ToArray();
        var dump = a.Save().Concat(b.Save()).Concat(tail).ToArray();

        var env = UBootEnvironment.Load(dump);
        Assert.Equal(2, env.Copies.Count);
        Assert.Equal(0, env.ActiveCopy); // flags 7 > 6
        Assert.Equal("1", env.Get("x"));
        env.Set("z", "3");
        env.Set("y", "");
        var saved = env.Save();
        Assert.Equal(dump[..0x400], saved[..0x400]); // the old copy stays as the fallback
        Assert.Equal(tail, saved[0x800..]);
        var again = UBootEnvironment.Load(saved);
        Assert.Equal(1, again.ActiveCopy);
        Assert.Equal(8, again.Copies[1].Flags);
        Assert.Equal(["x", "z"], again.Variables.Select(v => v.Name));

        // both copies when asked
        var both = UBootEnvironment.Load(env.Save(bothCopies: true));
        Assert.Equal(both.Copies[0].StoredCrc, both.Copies[1].StoredCrc);

        // flags wrap: 0 after 255 is the newer one
        a.Flags = 255;
        b.Flags = 0;
        Assert.Equal(1, UBootEnvironment.Load(a.Save().Concat(b.Save()).ToArray()).ActiveCopy);
    }

    [Fact]
    public void Damaged_and_odd_data_is_reported()
    {
        var bytes = UBootEnvironment.Create(UBootEnvironment.ParseText("a=1\n"), 0x400).Save();
        bytes[6] ^= 1;
        var env = UBootEnvironment.Load(bytes, new UBootEnvLoadOptions { Size = 0x400, Redundant = false });
        Assert.False(env.Copies[0].CrcOk);
        Assert.Contains(env.Warnings, w => w.Contains("CRC mismatch"));

        // an entry without '=', a duplicate, Latin-1 text
        var latin = System.Text.Encoding.Latin1.GetBytes("noequals\0k=1\0k=2\0n=café\0\0");
        var data = new byte[0x100];
        latin.CopyTo(data, 4);
        BitConverter.GetBytes(Crc32.Compute(data.AsSpan(4))).CopyTo(data, 0);
        env = UBootEnvironment.Load(data);
        Assert.True(env.Detected);
        Assert.Equal("café", env.Get("n"));
        Assert.Equal("2", env.Get("k"));
        Assert.Contains(env.Warnings, w => w.Contains("no name=value"));
        Assert.Contains(env.Warnings, w => w.Contains("more than once"));
        Assert.Contains(env.Warnings, w => w.Contains("Latin-1"));
    }

    [Fact]
    public void Text_form_and_limits()
    {
        var vars = UBootEnvironment.ParseText("﻿# comment\r\n\r\na=1\r\nb=x=y\nc=line\\\nnext\n#not=var\nd=");
        Assert.Equal(["a", "b", "c", "d"], vars.Select(v => v.Name));
        Assert.Equal("x=y", vars[1].Value);
        Assert.Equal("line\nnext", vars[2].Value);
        var env = UBootEnvironment.Create(vars, 0x100);
        Assert.Equal("a=1\nb=x=y\nc=line\\\nnext\nd=\n", env.ToText());
        Assert.Equal(env.ToText(), UBootEnvironment.Create(UBootEnvironment.ParseText(env.ToText()), 0x100).ToText());

        var ex = Assert.Throws<FormatException>(() => UBootEnvironment.ParseText("a=1\nbroken\n"));
        Assert.Contains("Line 2", ex.Message);
        Assert.Throws<FormatException>(() => UBootEnvironment.ParseText("=x\n"));

        // full: names and values must fit with the final empty entry
        var big = UBootEnvironment.Create([new UBootEnvVariable("v", new string('x', 0x100 - 4 - 3))], 0x100);
        Assert.Equal(0x100 - 4 + 1, big.UsedBytes);
        Assert.Throws<InvalidOperationException>(() => big.Save());
        big.Variables[0].Value = new string('x', 0x100 - 4 - 4);
        Assert.Equal(0x100, big.Save().Length);

        // set / delete / sort as U-Boot stores them
        env.Set("B", "upper");
        env.Set("a", "");
        env.Sort();
        Assert.Equal(["B", "b", "c", "d"], env.Variables.Select(v => v.Name));
        Assert.Throws<FormatException>(() => env.Set("x=y", "1"));
    }
}
