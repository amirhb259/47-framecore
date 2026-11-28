using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace ZenkaiBooster.UI;

/// <summary>
/// Renders the small Markdown subset used in release changelogs as plain WPF text elements (no browser, no links are
/// followed): ATX headings (#, ##, ###), bullet lists (-, *, +; nested by indentation), numbered lists, block quotes,
/// horizontal rules, fenced code blocks and paragraphs; inline **bold**, __bold__, *italic*, `code` and [text](url)
/// (shown as text, URL in the tooltip). Unknown syntax is shown verbatim. Rebuilt only when <see cref="Markdown"/> changes.
/// </summary>
public sealed class MarkdownView : StackPanel
{
    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(
        nameof(Markdown), typeof(string), typeof(MarkdownView),
        new PropertyMetadata(null, (d, _) => ((MarkdownView)d).Rebuild()));

    public string? Markdown { get => (string?)GetValue(MarkdownProperty); set => SetValue(MarkdownProperty, value); }

    private const int MaxLines = 400;   // a changelog longer than this is truncated (keeps the overlay responsive)

    private static readonly Regex Heading = new(@"^(#{1,6})\s+(.*?)\s*#*\s*$", RegexOptions.Compiled);
    private static readonly Regex Bullet = new(@"^(\s*)[-*+]\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex Numbered = new(@"^(\s*)(\d{1,3})[.)]\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex Rule = new(@"^\s*([-*_])(\s*\1){2,}\s*$", RegexOptions.Compiled);
    private static readonly Regex Inline = new(
        @"(\*\*(?<b>.+?)\*\*)|(__(?<b2>.+?)__)|(`(?<c>[^`]+)`)|(\[(?<lt>[^\]]+)\]\((?<lu>[^)\s]+)\))|(\*(?<i>[^*\s][^*]*?)\*)",
        RegexOptions.Compiled);

    private static readonly FontFamily UiFont = new("Segoe UI Variable Text, Segoe UI");
    private static readonly FontFamily DisplayFont = new("Segoe UI Variable Display, Segoe UI");
    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas");
    private static readonly Brush CodeBackground = Palette.Frozen(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
    private static readonly Brush RuleBrush = Palette.Frozen(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
    private static readonly Brush QuoteBar = Palette.Frozen(Color.FromArgb(0x80, 0xFF, 0x20, 0x38));

    private void Rebuild()
    {
        Children.Clear();
        string text = Markdown ?? "";
        if (string.IsNullOrWhiteSpace(text)) return;

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        int count = Math.Min(lines.Length, MaxLines);
        var paragraph = new StringBuilder();
        bool inCode = false;
        var code = new StringBuilder();

        for (int i = 0; i < count; i++)
        {
            string raw = lines[i].TrimEnd();

            if (raw.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                if (inCode)
                {
                    AddCodeBlock(code.ToString());
                    code.Clear();
                    inCode = false;
                }
                else
                {
                    FlushParagraph(paragraph);
                    inCode = true;
                }
                continue;
            }
            if (inCode)
            {
                if (code.Length > 0) code.Append('\n');
                code.Append(raw);
                continue;
            }

            if (raw.Length == 0)
            {
                FlushParagraph(paragraph);
                continue;
            }

            Match m;
            if ((m = Heading.Match(raw)).Success)
            {
                FlushParagraph(paragraph);
                AddHeading(m.Groups[1].Value.Length, m.Groups[2].Value);
            }
            else if (Rule.IsMatch(raw))
            {
                FlushParagraph(paragraph);
                Children.Add(new Border { Height = 1, Background = RuleBrush, Margin = new Thickness(0, 8, 0, 8) });
            }
            else if ((m = Bullet.Match(raw)).Success)
            {
                FlushParagraph(paragraph);
                AddListItem(IndentLevel(m.Groups[1].Value), "•", m.Groups[2].Value);
            }
            else if ((m = Numbered.Match(raw)).Success)
            {
                FlushParagraph(paragraph);
                AddListItem(IndentLevel(m.Groups[1].Value), m.Groups[2].Value + ".", m.Groups[3].Value);
            }
            else if (raw.TrimStart().StartsWith('>'))
            {
                FlushParagraph(paragraph);
                AddQuote(raw.TrimStart().TrimStart('>').Trim());
            }
            else
            {
                if (paragraph.Length > 0) paragraph.Append(' ');
                paragraph.Append(raw.Trim());
            }
        }

        if (inCode && code.Length > 0) AddCodeBlock(code.ToString());
        FlushParagraph(paragraph);
        if (lines.Length > MaxLines)
            Children.Add(MakeText("… (gekürzt – vollständige Versionshinweise auf GitHub)", 12, Palette.MuteBrush));

        // No trailing gap after the last block.
        if (Children.Count > 0 && Children[^1] is FrameworkElement last)
            last.Margin = new Thickness(last.Margin.Left, last.Margin.Top, last.Margin.Right, 0);
    }

    private static int IndentLevel(string whitespace)
    {
        int spaces = 0;
        foreach (char c in whitespace) spaces += c == '\t' ? 4 : 1;
        return Math.Min(spaces / 2, 4);
    }

    private void FlushParagraph(StringBuilder sb)
    {
        if (sb.Length == 0) return;
        var tb = MakeText(null, 12.5, Palette.TextDimBrush);
        AddInlines(tb.Inlines, sb.ToString());
        tb.Margin = new Thickness(0, 0, 0, 8);
        Children.Add(tb);
        sb.Clear();
    }

    private void AddHeading(int level, string text)
    {
        double size = level switch { 1 => 17, 2 => 15, _ => 13.5 };
        var tb = MakeText(null, size, level <= 2 ? Palette.TextBrush : Palette.TextDimBrush);
        tb.FontFamily = DisplayFont;
        tb.FontWeight = FontWeights.SemiBold;
        AddInlines(tb.Inlines, text);
        tb.Margin = new Thickness(0, Children.Count == 0 ? 0 : 10, 0, 6);
        Children.Add(tb);
    }

    private void AddListItem(int level, string marker, string text)
    {
        var grid = new Grid { Margin = new Thickness(4 + level * 16, 0, 0, 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(marker == "•" ? 14 : 22) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var mark = MakeText(marker, 12.5, marker == "•" ? Palette.RedHotBrush : Palette.TextDimBrush);
        mark.TextWrapping = TextWrapping.NoWrap;
        grid.Children.Add(mark);

        var body = MakeText(null, 12.5, Palette.TextBrush);
        AddInlines(body.Inlines, text);
        Grid.SetColumn(body, 1);
        grid.Children.Add(body);
        Children.Add(grid);
    }

    private void AddQuote(string text)
    {
        var tb = MakeText(null, 12.5, Palette.TextDimBrush);
        tb.FontStyle = FontStyles.Italic;
        AddInlines(tb.Inlines, text);
        Children.Add(new Border
        {
            BorderBrush = QuoteBar,
            BorderThickness = new Thickness(2, 0, 0, 0),
            Padding = new Thickness(10, 2, 0, 2),
            Margin = new Thickness(0, 0, 0, 8),
            Child = tb
        });
    }

    private void AddCodeBlock(string text)
    {
        var tb = MakeText(text, 11.5, Palette.TextBrush);
        tb.FontFamily = MonoFont;
        tb.TextWrapping = TextWrapping.Wrap;
        Children.Add(new Border
        {
            Background = CodeBackground,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 0, 0, 8),
            Child = tb
        });
    }

    private static TextBlock MakeText(string? text, double size, Brush foreground)
    {
        var tb = new TextBlock
        {
            FontFamily = UiFont,
            FontSize = size,
            Foreground = foreground,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = Math.Round(size * 1.45),
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight
        };
        TextOptions.SetTextFormattingMode(tb, TextFormattingMode.Display);
        if (text is not null) tb.Text = text;
        return tb;
    }

    private static void AddInlines(InlineCollection target, string text)
    {
        int pos = 0;
        foreach (Match m in Inline.Matches(text))
        {
            if (m.Index > pos) target.Add(new Run(text[pos..m.Index]));
            if (m.Groups["b"].Success) target.Add(new Bold(new Run(m.Groups["b"].Value)));
            else if (m.Groups["b2"].Success) target.Add(new Bold(new Run(m.Groups["b2"].Value)));
            else if (m.Groups["i"].Success) target.Add(new Italic(new Run(m.Groups["i"].Value)));
            else if (m.Groups["c"].Success)
                target.Add(new Run(m.Groups["c"].Value) { FontFamily = MonoFont, Background = CodeBackground });
            else if (m.Groups["lt"].Success)
            {
                var span = new Span(new Run(m.Groups["lt"].Value))
                {
                    Foreground = Palette.RedHotBrush,
                    TextDecorations = TextDecorations.Underline,
                    ToolTip = m.Groups["lu"].Value
                };
                target.Add(span);
            }
            pos = m.Index + m.Length;
        }
        if (pos < text.Length) target.Add(new Run(text[pos..]));
    }
}
