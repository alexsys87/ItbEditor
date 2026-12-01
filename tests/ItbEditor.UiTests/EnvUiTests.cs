using System.IO;
using System.Windows;
using ItbEditor.Core.UBootEnv;
using ItbEditor.Services;
using Xunit;

namespace ItbEditor.UiTests;

public class EnvUiTests
{
    [Fact]
    public void Opens_edits_and_saves_a_redundant_dump() => UiHost.Run(async () =>
    {
        var messages = new List<string>();
        Dialogs.Answer = m =>
        {
            messages.Add(m);
            return null;
        };
        try
        {
            await Run(messages);
        }
        finally
        {
            Dialogs.Answer = null;
        }
    });

    private static async Task Run(List<string> messages)
    {
        Directory.CreateDirectory(UiHost.WorkDir);
        var vars = UBootEnvironment.ParseText("bootcmd=run distro_bootcmd\nbootargs=console=ttyS0,115200 root=/dev/mmcblk0p2 rw\nbootdelay=3\nbaudrate=115200\nethaddr=02:00:00:00:00:01\nmulti=line one\\\nline two\n");
        var a = UBootEnvironment.Create(vars, 0x4000, redundant: true, padByte: 0);
        a.Flags = 5;
        var b = UBootEnvironment.Create(UBootEnvironment.ParseText("bootdelay=9\n"), 0x4000, redundant: true, padByte: 0);
        b.Flags = 4;
        var path = Path.Combine(UiHost.WorkDir, "env-dump.bin");
        File.WriteAllBytes(path, [.. a.Save(), .. b.Save(), .. new byte[100]]);

        // the general Open finds it by the CRC
        var w = UiHost.Window;
        var page = w.EnvPage;
        w.OpenPath(path);
        Assert.True(await UiHost.Until(() => page.FilePath == path && page.Visibility == Visibility.Visible));
        Assert.Equal(6, page.Rows.Count);
        Assert.Equal(2, page.Environment!.Copies.Count);
        Assert.Contains("copy 1 is active", page.LayoutNote.Text);
        Assert.True(page.BothCopiesCheck.IsEnabled);
        await UiHost.Idle(200);
        UiHost.Screenshot(w, "7-env-dark");

        // filter
        page.FilterBox.Text = "boot";
        await UiHost.Idle(50);
        Assert.Equal(3, page.VarGrid.Items.Count);
        page.FilterBox.Text = "";

        // import merges, text mode edits everything
        page.ImportText("bootdelay=0\nnewvar=hello\n");
        Assert.Equal("0", page.Rows.Single(r => r.Name == "bootdelay").Value);
        Assert.True(page.IsDirty);
        page.TextMode.IsChecked = true;
        await UiHost.Idle(50);
        Assert.Contains("multi=line one\\\nline two", page.TextEditor.Text);
        page.TextEditor.Text = page.TextEditor.Text.Replace("baudrate=115200\n", "");
        page.TableMode.IsChecked = true;
        await UiHost.Idle(50);
        Assert.DoesNotContain(page.Rows, r => r.Name == "baudrate");
        Assert.Equal("line one\nline two", page.Rows.Single(r => r.Name == "multi").Value);

        // a text that does not read keeps the text mode
        page.TextMode.IsChecked = true;
        page.TextEditor.Text += "broken line\n";
        page.TableMode.IsChecked = true;
        await UiHost.Idle(100);
        Assert.True(page.TextMode.IsChecked);
        Assert.Contains("broken line", page.TextEditor.Text); // what was typed stays
        Assert.Contains(messages, m => m.Contains("expected name=value"));
        page.TextEditor.Text = page.TextEditor.Text.Replace("broken line\n", "");
        page.TableMode.IsChecked = true;

        Assert.True(await page.SaveAsync(false));
        Assert.False(page.IsDirty);
        var saved = UBootEnvironment.Load(File.ReadAllBytes(path));
        Assert.Equal(1, saved.ActiveCopy); // written into the inactive copy, flags 6
        Assert.Equal(6, saved.Copies[1].Flags);
        Assert.Equal("0", saved.Get("bootdelay"));
        Assert.Equal("hello", saved.Get("newvar"));
        Assert.Null(saved.Get("baudrate"));
        Assert.Equal(new byte[100], File.ReadAllBytes(path)[0x8000..]);
        Assert.Contains("copy 2 is active", page.LayoutNote.Text);

        // too much for the size: an error, nothing written
        var before = File.ReadAllBytes(path);
        page.SizeBox.Text = "0x40";
        Assert.Contains("one new copy", page.LayoutNote.Text);
        messages.Clear();
        Assert.False(await page.SaveAsync(false));
        Assert.Contains(messages, m => m.Contains("bytes but the environment holds"));
        Assert.Equal(0x4000, page.Environment!.Size); // a failed save leaves the environment as it was
        Assert.Equal(before, File.ReadAllBytes(path));
        page.SizeBox.Text = "0x4000";

        ThemeService.Apply("Light");
        await UiHost.Idle(200);
        UiHost.Screenshot(w, "8-env-light");
        ThemeService.Apply("Dark");
        Assert.True(await page.SaveAsync(false));
    }
}
