using System.Windows;
using System.Windows.Input;
using ItbEditor.Core.Util;
using ItbEditor.Services;

namespace ItbEditor.Popups;

/// <summary>Paged read-only hex dump (64 KiB per page).</summary>
public partial class HexViewerWindow
{
    private const int PageSize = 64 * 1024;
    private readonly byte[] _data;
    private long _offset;

    public HexViewerWindow(string name, byte[] data)
    {
        InitializeComponent();
        _data = data;
        var title = Loc.F("Hex.Title", name, Hex.Size(data.Length));
        Title = title;
        HexTitleBar.Title = title;
        ShowPage(0);
    }

    private void ShowPage(long offset)
    {
        _offset = Math.Clamp(offset / 16 * 16, 0, Math.Max(0, _data.Length - 1) / 16 * 16);
        int len = (int)Math.Min(PageSize, _data.Length - _offset);
        HexBox.Text = len > 0 ? Hex.Dump(_data.AsSpan((int)_offset, len), _offset) : "";
        RangeText.Text = Loc.F("Hex.Range", _offset, _offset + Math.Max(0, len - 1), _data.Length);
        OffsetBox.Text = $"0x{_offset:x}";
    }

    private void OnGo(object sender, RoutedEventArgs e)
    {
        if (Hex.TryParseNumber(OffsetBox.Text, out var off)) ShowPage((long)Math.Min(off, (ulong)Math.Max(0, _data.Length - 1)));
    }

    private void OnOffsetKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnGo(sender, e);
    }

    private void OnPrev(object sender, RoutedEventArgs e) => ShowPage(_offset - PageSize);

    private void OnNext(object sender, RoutedEventArgs e)
    {
        if (_offset + PageSize < _data.Length) ShowPage(_offset + PageSize);
    }
}
