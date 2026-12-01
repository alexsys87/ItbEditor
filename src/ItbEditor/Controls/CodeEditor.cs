using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using ItbEditor.Services;

namespace ItbEditor.Controls;

/// <summary>Token categories used by the DTS syntax highlighter.</summary>
public enum DtsTokenKind
{
    Text,
    Comment,
    String,
    Number,
    Keyword,
    Preprocessor,
    Label,
    Reference,
    Property,
    Node,
    Constant,
    Punctuation,
}

public readonly record struct DtsToken(int Start, int Length, DtsTokenKind Kind);

/// <summary>Line-based DTS / ITS tokenizer for syntax highlighting.</summary>
public static class DtsHighlighter
{
    private static readonly HashSet<string> Directives =
        ["include", "include_next", "define", "undef", "if", "ifdef", "ifndef", "elif", "else", "endif", "error", "warning", "pragma", "line"];

    private static bool IsNameChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is ',' or '.' or '_' or '+' or '*' or '#' or '?' or '@' or '-';

    public static List<DtsToken> Tokenize(string line, ref bool inComment)
    {
        var list = new List<DtsToken>();
        int i = 0;
        int n = line.Length;

        if (inComment)
        {
            int end = line.IndexOf("*/", StringComparison.Ordinal);
            if (end < 0)
            {
                if (n > 0) list.Add(new DtsToken(0, n, DtsTokenKind.Comment));
                return list;
            }
            list.Add(new DtsToken(0, end + 2, DtsTokenKind.Comment));
            i = end + 2;
            inComment = false;
        }

        // preprocessor directive line
        int firstNonWs = 0;
        while (firstNonWs < n && char.IsWhiteSpace(line[firstNonWs])) firstNonWs++;
        if (i <= firstNonWs && firstNonWs < n && line[firstNonWs] == '#')
        {
            int w = firstNonWs + 1;
            while (w < n && line[w] == ' ') w++;
            int ws = w;
            while (w < n && char.IsAsciiLetter(line[w])) w++;
            if (Directives.Contains(line[ws..w]))
            {
                int cmt = line.IndexOf("//", w, StringComparison.Ordinal);
                int end = cmt < 0 ? n : cmt;
                list.Add(new DtsToken(firstNonWs, w - firstNonWs, DtsTokenKind.Preprocessor));
                if (end > w) AddRestOfDirective(line, w, end, list);
                if (cmt >= 0) list.Add(new DtsToken(cmt, n - cmt, DtsTokenKind.Comment));
                return list;
            }
        }

        while (i < n)
        {
            char c = line[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }
            if (c == '/' && i + 1 < n && line[i + 1] == '/')
            {
                list.Add(new DtsToken(i, n - i, DtsTokenKind.Comment));
                return list;
            }
            if (c == '/' && i + 1 < n && line[i + 1] == '*')
            {
                int end = line.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0)
                {
                    list.Add(new DtsToken(i, n - i, DtsTokenKind.Comment));
                    inComment = true;
                    return list;
                }
                list.Add(new DtsToken(i, end + 2 - i, DtsTokenKind.Comment));
                i = end + 2;
                continue;
            }
            if (c == '"' || c == '\'')
            {
                int j = i + 1;
                while (j < n && line[j] != c)
                {
                    if (line[j] == '\\') j++;
                    j++;
                }
                j = Math.Min(n, j + 1);
                list.Add(new DtsToken(i, j - i, DtsTokenKind.String));
                i = j;
                continue;
            }
            if (c == '/' && i + 1 < n && char.IsAsciiLetter(line[i + 1]))
            {
                int j = i + 1;
                while (j < n && (char.IsAsciiLetterOrDigit(line[j]) || line[j] == '-')) j++;
                if (j < n && line[j] == '/')
                {
                    list.Add(new DtsToken(i, j + 1 - i, DtsTokenKind.Keyword));
                    i = j + 1;
                    continue;
                }
            }
            if (c == '&')
            {
                int j = i + 1;
                if (j < n && line[j] == '{')
                {
                    int end = line.IndexOf('}', j);
                    j = end < 0 ? n : end + 1;
                }
                else
                {
                    while (j < n && (char.IsAsciiLetterOrDigit(line[j]) || line[j] == '_')) j++;
                }
                list.Add(new DtsToken(i, j - i, j - i > 1 ? DtsTokenKind.Reference : DtsTokenKind.Punctuation));
                i = j;
                continue;
            }
            if (char.IsAsciiDigit(c))
            {
                int j = i;
                while (j < n && (char.IsAsciiLetterOrDigit(line[j]) || line[j] == '_')) j++;
                // node names like "cpu@0" are handled by the identifier branch; this is a plain number
                list.Add(new DtsToken(i, j - i, DtsTokenKind.Number));
                i = j;
                continue;
            }
            if (IsNameChar(c))
            {
                int j = i;
                while (j < n && IsNameChar(line[j])) j++;
                var word = line[i..j];
                int k = j;
                while (k < n && line[k] == ' ' || k < n && line[k] == '\t') k++;
                char next = k < n ? line[k] : '\0';
                DtsTokenKind kind;
                if (j < n && line[j] == ':' && (j + 1 >= n || line[j + 1] != ':') && IsLabel(word))
                {
                    list.Add(new DtsToken(i, j + 1 - i, DtsTokenKind.Label));
                    i = j + 1;
                    continue;
                }
                if (next == '{') kind = DtsTokenKind.Node;
                else if (next is '=' or ';') kind = DtsTokenKind.Property;
                else if (IsConstant(word)) kind = DtsTokenKind.Constant;
                else kind = DtsTokenKind.Text;
                list.Add(new DtsToken(i, j - i, kind));
                i = j;
                continue;
            }
            list.Add(new DtsToken(i, 1, DtsTokenKind.Punctuation));
            i++;
        }
        return list;
    }

    private static void AddRestOfDirective(string line, int start, int end, List<DtsToken> list)
    {
        int i = start;
        while (i < end)
        {
            char c = line[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '"' || c == '<')
            {
                char close = c == '"' ? '"' : '>';
                int j = line.IndexOf(close, i + 1);
                j = j < 0 || j >= end ? end : j + 1;
                list.Add(new DtsToken(i, j - i, DtsTokenKind.String));
                i = j;
                continue;
            }
            int s = i;
            while (i < end && !char.IsWhiteSpace(line[i])) i++;
            var word = line[s..i];
            list.Add(new DtsToken(s, i - s, char.IsAsciiDigit(word[0]) ? DtsTokenKind.Number : IsConstant(word) ? DtsTokenKind.Constant : DtsTokenKind.Text));
        }
    }

    private static bool IsLabel(string w) =>
        w.Length > 0 && (char.IsAsciiLetter(w[0]) || w[0] == '_') && w.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_');

    private static bool IsConstant(string w) =>
        w.Length > 1 && w.Any(char.IsAsciiLetter) && w.All(ch => char.IsAsciiLetterUpper(ch) || char.IsAsciiDigit(ch) || ch == '_');

    /// <summary>For every line (split on '\n'), whether it starts inside a block comment.</summary>
    public static List<bool> ComputeCommentStates(string text)
    {
        var states = new List<bool> { false };
        bool inComment = false;
        bool inString = false;
        char quote = '\0';
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\n')
            {
                inString = false;
                states.Add(inComment);
                continue;
            }
            if (inComment)
            {
                if (c == '*' && i + 1 < text.Length && text[i + 1] == '/')
                {
                    inComment = false;
                    i++;
                }
                continue;
            }
            if (inString)
            {
                if (c == '\\') i++;
                else if (c == quote) inString = false;
                continue;
            }
            if (c == '"' || c == '\'')
            {
                inString = true;
                quote = c;
            }
            else if (c == '/' && i + 1 < text.Length)
            {
                if (text[i + 1] == '*')
                {
                    inComment = true;
                    i++;
                }
                else if (text[i + 1] == '/')
                {
                    while (i + 1 < text.Length && text[i + 1] != '\n') i++;
                }
            }
        }
        return states;
    }
}

/// <summary>
/// Lightweight code editor: a standard TextBox (undo, selection, IME, clipboard) with
/// transparent text, a syntax-highlighting layer drawn underneath it, a line-number
/// gutter and error-line markers. Positions are taken from the TextBox itself, so the
/// highlighting stays aligned with tabs, fonts and scrolling.
/// </summary>
public sealed class CodeEditor : Border
{
    private readonly HighlightLayer _layer;
    private readonly LineNumberGutter _gutter;
    private List<bool>? _commentStates;
    private bool _highlighting = true;
    private bool _renderQueued;
    private readonly Dictionary<DtsTokenKind, Brush> _brushes = [];
    private Brush _textBrush = Brushes.White;

    public CodeEditor()
    {
        Editor = new TextBox
        {
            AcceptsReturn = true,
            AcceptsTab = true,
            TextWrapping = TextWrapping.NoWrap,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(4, 2, 4, 2),
            IsUndoEnabled = true,
            UndoLimit = 2000,
            FontSize = 13,
            Template = BuildTemplate(),
        };
        Editor.SetResourceReference(Control.FontFamilyProperty, "CodeFont");
        Editor.SetResourceReference(TextBoxBase.SelectionBrushProperty, "SystemAccentColorPrimaryBrush");
        Editor.SelectionOpacity = 0.4;

        _layer = new HighlightLayer(this) { IsHitTestVisible = false, ClipToBounds = true };
        _gutter = new LineNumberGutter(this) { Width = 52, ClipToBounds = true };

        var host = new Grid();
        host.Children.Add(_layer);
        host.Children.Add(Editor);

        var gutterBorder = new Border { Child = _gutter, BorderThickness = new Thickness(0, 0, 1, 0) };
        gutterBorder.SetResourceReference(BorderBrushProperty, "DividerStrokeColorDefaultBrush");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(gutterBorder, 0);
        Grid.SetColumn(host, 1);
        grid.Children.Add(gutterBorder);
        grid.Children.Add(host);
        Child = grid;

        SetResourceReference(BackgroundProperty, "ControlFillColorDefaultBrush");
        SetResourceReference(BorderBrushProperty, "ControlStrokeColorDefaultBrush");
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(6);
        Padding = new Thickness(0, 2, 0, 2);

        Editor.TextChanged += (_, _) =>
        {
            _commentStates = null;
            ErrorLines.Clear();
            WarningLines.Clear();
            QueueRender();
            TextChanged?.Invoke(this, EventArgs.Empty);
        };
        Editor.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => QueueRender()));
        Editor.SizeChanged += (_, _) => QueueRender();
        Editor.SelectionChanged += (_, _) =>
        {
            _gutter.InvalidateVisual();
            CaretMoved?.Invoke(this, EventArgs.Empty);
        };
        ThemeService.ThemeChanged += (_, _) => UpdatePalette();
        Loaded += (_, _) => UpdatePalette();
        UpdatePalette();
    }

    public TextBox Editor { get; }

    public event EventHandler? TextChanged;
    public event EventHandler? CaretMoved;

    /// <summary>0-based line numbers that are marked as having errors.</summary>
    public HashSet<int> ErrorLines { get; } = [];

    /// <summary>Zero-based lines with a warning (amber underline) and no error.</summary>
    public HashSet<int> WarningLines { get; } = [];

    public string Text
    {
        get => Editor.Text;
        set
        {
            Editor.Text = value;
            Editor.CaretIndex = 0;
            Editor.ScrollToHome();
        }
    }

    public bool HighlightingEnabled
    {
        get => _highlighting;
        set
        {
            _highlighting = value;
            UpdatePalette();
        }
    }

    public double EditorFontSize
    {
        get => Editor.FontSize;
        set
        {
            Editor.FontSize = Math.Clamp(value, 8, 32);
            QueueRender();
        }
    }

    private static ControlTemplate BuildTemplate()
    {
        var template = new ControlTemplate(typeof(TextBox));
        var sv = new FrameworkElementFactory(typeof(ScrollViewer), "PART_ContentHost");
        sv.SetValue(UIElement.FocusableProperty, false);
        sv.SetValue(Control.BackgroundProperty, Brushes.Transparent);
        sv.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        sv.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        template.VisualTree = sv;
        return template;
    }

    private void UpdatePalette()
    {
        bool dark = ThemeService.IsDark;
        _textBrush = TryFindResource("TextFillColorPrimaryBrush") as Brush ?? (dark ? Brushes.White : Brushes.Black);
        Brush B(string light, string darkColor) => Freeze(new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? darkColor : light)));
        _brushes[DtsTokenKind.Comment] = B("#008000", "#6A9955");
        _brushes[DtsTokenKind.String] = B("#A31515", "#CE9178");
        _brushes[DtsTokenKind.Number] = B("#098658", "#B5CEA8");
        _brushes[DtsTokenKind.Keyword] = B("#AF00DB", "#C586C0");
        _brushes[DtsTokenKind.Preprocessor] = B("#0000FF", "#569CD6");
        _brushes[DtsTokenKind.Label] = B("#267F99", "#4EC9B0");
        _brushes[DtsTokenKind.Reference] = B("#0070C1", "#4FC1FF");
        _brushes[DtsTokenKind.Property] = B("#001080", "#9CDCFE");
        _brushes[DtsTokenKind.Node] = B("#795E26", "#DCDCAA");
        _brushes[DtsTokenKind.Constant] = B("#0070C1", "#4FC1FF");
        _brushes[DtsTokenKind.Text] = _textBrush;
        _brushes[DtsTokenKind.Punctuation] = _textBrush;

        Editor.Foreground = _highlighting ? Brushes.Transparent : _textBrush;
        Editor.CaretBrush = _textBrush;
        _layer.Visibility = _highlighting ? Visibility.Visible : Visibility.Collapsed;
        QueueRender();
    }

    private static Brush Freeze(SolidColorBrush b)
    {
        b.Freeze();
        return b;
    }

    internal Brush BrushFor(DtsTokenKind kind) => _brushes.TryGetValue(kind, out var b) ? b : _textBrush;
    internal Brush TextBrush => _textBrush;

    internal List<bool> CommentStates => _commentStates ??= DtsHighlighter.ComputeCommentStates(Editor.Text);

    private void QueueRender()
    {
        if (_renderQueued) return;
        _renderQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _renderQueued = false;
            _layer.InvalidateVisual();
            _gutter.InvalidateVisual();
        }));
    }

    // ------------------------------------------------------------------ navigation helpers

    public void GoToLine(int line, int column = 1)
    {
        int count = Editor.LineCount;
        if (count <= 0) return;
        int l = Math.Clamp(line - 1, 0, count - 1);
        int start = Editor.GetCharacterIndexFromLineIndex(l);
        if (start < 0) return;
        int len = Editor.GetLineLength(l);
        Editor.Focus();
        Editor.Select(start + Math.Clamp(column - 1, 0, Math.Max(0, len)), 0);
        Editor.ScrollToLine(l);
        QueueRender();
    }

    public (int Line, int Column) CaretPosition
    {
        get
        {
            int idx = Editor.CaretIndex;
            int line = Editor.GetLineIndexFromCharacterIndex(idx);
            if (line < 0) return (1, 1);
            int col = idx - Editor.GetCharacterIndexFromLineIndex(line);
            return (line + 1, col + 1);
        }
    }

    /// <summary>Finds and selects the next occurrence. Returns false if not found.</summary>
    public bool Find(string what, bool matchCase, bool backwards = false)
    {
        if (string.IsNullOrEmpty(what)) return false;
        var text = Editor.Text;
        var cmp = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        int idx;
        if (!backwards)
        {
            int from = Editor.SelectionStart + Editor.SelectionLength;
            idx = from <= text.Length ? text.IndexOf(what, from, cmp) : -1;
            if (idx < 0) idx = text.IndexOf(what, 0, cmp);
        }
        else
        {
            int from = Editor.SelectionStart - 1;
            idx = from >= 0 ? text.LastIndexOf(what, from, cmp) : -1;
            if (idx < 0) idx = text.LastIndexOf(what, cmp);
        }
        if (idx < 0) return false;
        Editor.Focus();
        Editor.Select(idx, what.Length);
        Editor.ScrollToLine(Editor.GetLineIndexFromCharacterIndex(idx));
        return true;
    }

    /// <summary>Replaces the current match (if selected) and finds the next one.</summary>
    public bool ReplaceNext(string what, string with, bool matchCase)
    {
        var cmp = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (Editor.SelectionLength == what.Length && string.Equals(Editor.SelectedText, what, cmp))
            Editor.SelectedText = with;
        return Find(what, matchCase);
    }

    public int ReplaceAll(string what, string with, bool matchCase)
    {
        if (string.IsNullOrEmpty(what)) return 0;
        var cmp = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var text = Editor.Text;
        int count = 0, idx = 0;
        var sb = new System.Text.StringBuilder();
        while (true)
        {
            int next = text.IndexOf(what, idx, cmp);
            if (next < 0) break;
            sb.Append(text, idx, next - idx).Append(with);
            idx = next + what.Length;
            count++;
        }
        if (count == 0) return 0;
        sb.Append(text, idx, text.Length - idx);
        // keep undo history: replace through the selection API
        Editor.SelectAll();
        Editor.SelectedText = sb.ToString();
        Editor.Select(0, 0);
        return count;
    }

    public void MarkErrorLines(IEnumerable<int> oneBasedLines) => MarkLines(oneBasedLines, []);

    /// <summary>Underlines lines with errors (red) and warnings (amber); both one-based.</summary>
    public void MarkLines(IEnumerable<int> errorLines, IEnumerable<int> warningLines)
    {
        ErrorLines.Clear();
        WarningLines.Clear();
        foreach (var l in errorLines) ErrorLines.Add(l - 1);
        foreach (var l in warningLines)
            if (!ErrorLines.Contains(l - 1)) WarningLines.Add(l - 1);
        QueueRender();
    }

    // ------------------------------------------------------------------ rendering layers

    private sealed class HighlightLayer(CodeEditor owner) : FrameworkElement
    {
        private static readonly Pen ErrorPen = CreatePen(Color.FromRgb(0xE5, 0x39, 0x35));
        private static readonly Pen WarningPen = CreatePen(Color.FromRgb(0xE0, 0x9B, 0x16));

        private static Pen CreatePen(Color color)
        {
            var p = new Pen(new SolidColorBrush(color), 1.5);
            p.Freeze();
            return p;
        }

        protected override void OnRender(DrawingContext dc)
        {
            var tb = owner.Editor;
            var text = tb.Text;
            if (text.Length == 0 || !tb.IsLoaded) return;
            int lineCount = tb.LineCount;
            if (lineCount <= 0) return;
            int first = tb.GetFirstVisibleLineIndex();
            int last = Math.Min(tb.GetLastVisibleLineIndex(), lineCount - 1);
            if (first < 0 || last < first) return;

            var states = owner.CommentStates;
            var typeface = new Typeface(tb.FontFamily, tb.FontStyle, tb.FontWeight, tb.FontStretch);
            double ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            double maxX = ActualWidth;

            for (int line = first; line <= last; line++)
            {
                int start = tb.GetCharacterIndexFromLineIndex(line);
                if (start < 0) continue;
                if (start > text.Length) break; // layout lags behind a text change; the next pass redraws
                int len = tb.GetLineLength(line);
                if (start + len > text.Length) len = text.Length - start;
                var lineText = text.Substring(start, Math.Max(0, len)).TrimEnd('\r', '\n');
                bool inComment = line < states.Count && states[line];
                var tokens = DtsHighlighter.Tokenize(lineText, ref inComment);

                Rect? firstRect = null, lastRect = null;
                foreach (var tok in tokens)
                {
                    // split on tabs so every piece is positioned by the TextBox itself
                    int p = tok.Start;
                    int end = tok.Start + tok.Length;
                    while (p < end)
                    {
                        if (lineText[p] == '\t' || lineText[p] == ' ' && tok.Kind != DtsTokenKind.String && tok.Kind != DtsTokenKind.Comment)
                        {
                            p++;
                            continue;
                        }
                        int q = p;
                        while (q < end && lineText[q] != '\t') q++;
                        var r = tb.GetRectFromCharacterIndex(start + p);
                        if (r.IsEmpty) break;
                        var pt = tb.TranslatePoint(r.TopLeft, this);
                        if (pt.X > maxX) break;
                        var ft = new FormattedText(lineText.Substring(p, q - p), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                            typeface, tb.FontSize, owner.BrushFor(tok.Kind), ppd);
                        dc.DrawText(ft, pt);
                        firstRect ??= new Rect(pt, r.Size);
                        lastRect = new Rect(new Point(pt.X + ft.WidthIncludingTrailingWhitespace, pt.Y), r.Size);
                        p = q;
                    }
                }

                bool isError = owner.ErrorLines.Contains(line);
                if ((isError || owner.WarningLines.Contains(line)) && firstRect is { } fr && lastRect is { } lr)
                {
                    double y = fr.Bottom - 1;
                    // wavy underline
                    var geo = new StreamGeometry();
                    using (var ctx = geo.Open())
                    {
                        ctx.BeginFigure(new Point(fr.Left, y), false, false);
                        bool up = true;
                        for (double x = fr.Left + 3; x <= Math.Max(lr.Left, fr.Left + 12); x += 3)
                        {
                            ctx.LineTo(new Point(x, up ? y - 2 : y), true, false);
                            up = !up;
                        }
                    }
                    geo.Freeze();
                    dc.DrawGeometry(null, isError ? ErrorPen : WarningPen, geo);
                }
            }
        }
    }

    private sealed class LineNumberGutter(CodeEditor owner) : FrameworkElement
    {
        protected override void OnRender(DrawingContext dc)
        {
            var tb = owner.Editor;
            if (!tb.IsLoaded) return;
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
            // LineCount is 0 until the TextBox has laid out its text (e.g. first time the tab is shown);
            // querying line indexes before that throws ArgumentOutOfRangeException.
            int lineCount = tb.LineCount;
            if (lineCount <= 0) return;
            int first = Math.Clamp(tb.GetFirstVisibleLineIndex(), 0, lineCount - 1);
            int last = Math.Min(tb.GetLastVisibleLineIndex(), lineCount - 1);
            if (last < first) last = first;
            var typeface = new Typeface(tb.FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            double ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var dim = owner.TryFindResource("TextFillColorTertiaryBrush") as Brush ?? Brushes.Gray;
            int caretLine = tb.GetLineIndexFromCharacterIndex(tb.CaretIndex);

            for (int line = first; line <= last; line++)
            {
                int start = tb.GetCharacterIndexFromLineIndex(line);
                if (start < 0) continue;
                var r = tb.GetRectFromCharacterIndex(start);
                if (r.IsEmpty) continue;
                var pt = tb.TranslatePoint(new Point(0, r.Top), this);
                var brush = owner.ErrorLines.Contains(line) ? Brushes.IndianRed
                    : owner.WarningLines.Contains(line) ? Brushes.Goldenrod
                    : line == caretLine ? owner.TextBrush : dim;
                var ft = new FormattedText((line + 1).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, typeface, tb.FontSize * 0.92, brush, ppd);
                dc.DrawText(ft, new Point(ActualWidth - ft.Width - 8, pt.Y + (r.Height - ft.Height) / 2));
            }
        }
    }
}
