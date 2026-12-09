using System.Linq;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using AIKnowledgeBase.Infrastructure.Parsing;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace AIKnowledgeBase.App.Views;

/// <summary>
/// 轻量 Markdown 渲染：把回答里的标题 / 粗体 / 斜体 / 行内代码 / 代码块 /
/// 列表 / 引用 / 链接 / 分割线 / 管道表格转成 Avalonia 控件，避免原始 Markdown 符号直接显示。
/// 只覆盖对话场景常见语法，未知块降级为纯文本。
/// </summary>
internal static class MarkdownRenderer
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .Build();
    private const string MonoFont = "Consolas,Monaco,monospace";

    public static Control Render(string? markdown, IBrush foreground, double fontSize = 13)
    {
        var root = new StackPanel { Spacing = 6 };
        if (string.IsNullOrWhiteSpace(markdown))
        {
            root.Children.Add(new TextBlock { Text = "", FontSize = fontSize, Foreground = foreground });
            return root;
        }

        var doc = Markdown.Parse(MarkdownTableNormalizer.Normalize(markdown), Pipeline);
        foreach (var block in doc)
            AddBlock(root, block, foreground, fontSize, 0);

        if (root.Children.Count == 0)
            root.Children.Add(new TextBlock
            {
                Text = markdown, FontSize = fontSize, Foreground = foreground, TextWrapping = TextWrapping.Wrap
            });
        return root;
    }

    private static void AddBlock(Panel parent, Block block, IBrush foreground, double fontSize, int depth)
    {
        if (depth > 6) return; // 防止异常深层嵌套

        switch (block)
        {
            case HeadingBlock heading:
            {
                var scale = heading.Level switch { 1 => 1.45, 2 => 1.28, 3 => 1.15, _ => 1.08 };
                var tb = NewTextBlock(fontSize * scale, foreground, FontStyle.Normal);
                tb.FontWeight = FontWeight.SemiBold;
                tb.Margin = new Thickness(0, 2, 0, 0);
                AddInlines(tb, heading.Inline, foreground, fontSize * scale, false, false, false);
                parent.Children.Add(tb);
                break;
            }
            case ParagraphBlock paragraph:
            {
                var tb = NewTextBlock(fontSize, foreground, FontStyle.Normal);
                AddInlines(tb, paragraph.Inline, foreground, fontSize, false, false, false);
                parent.Children.Add(tb);
                break;
            }
            case ListBlock list:
            {
                var listPanel = new StackPanel { Spacing = 4, Margin = new Thickness(8, 0, 0, 0) };
                var index = 1;
                foreach (var item in list)
                {
                    if (item is not ListItemBlock listItem) continue;
                    var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
                    row.Children.Add(new TextBlock
                    {
                        Text = list.IsOrdered ? $"{index++}." : "•",
                        FontSize = fontSize, Foreground = foreground,
                        Width = 20, TextAlignment = TextAlignment.Center
                    });
                    var content = new StackPanel { Spacing = 2 };
                    foreach (var child in listItem)
                        AddBlock(content, child, foreground, fontSize, depth + 1);
                    Grid.SetColumn(content, 1);
                    row.Children.Add(content);
                    listPanel.Children.Add(row);
                }
                parent.Children.Add(listPanel);
                break;
            }
            case QuoteBlock quote:
            {
                var border = new Border
                {
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    BorderBrush = Brush("BrandSoftBrush", new SolidColorBrush(Color.FromArgb(255, 46, 93, 78))),
                    Padding = new Thickness(10, 4, 4, 4),
                    Margin = new Thickness(4, 0, 0, 0)
                };
                var inner = new StackPanel { Spacing = 4 };
                foreach (var child in quote)
                    AddBlock(inner, child, foreground, fontSize, depth + 1);
                border.Child = inner;
                parent.Children.Add(border);
                break;
            }
            case FencedCodeBlock fence:
            {
                parent.Children.Add(MakeCodeBlock(fence.Lines.ToString(), foreground, fontSize));
                break;
            }
            case CodeBlock code:
            {
                parent.Children.Add(MakeCodeBlock(code.Lines.ToString(), foreground, fontSize));
                break;
            }
            case ThematicBreakBlock:
            {
                parent.Children.Add(new Border
                {
                    Height = 1, Margin = new Thickness(0, 4, 0, 4),
                    Background = Brush("BorderBrush", new SolidColorBrush(Color.FromArgb(255, 220, 220, 220)))
                });
                break;
            }
            case Table table:
            {
                parent.Children.Add(MakeTable(table, foreground, fontSize));
                break;
            }
            default:
            {
                // HtmlBlock 等未专门处理的块：保留原始文本降级显示
                var text = block is HtmlBlock html ? html.Lines.ToString() : "";
                if (!string.IsNullOrWhiteSpace(text))
                {
                    var tb = NewTextBlock(fontSize, foreground, FontStyle.Normal);
                    tb.Text = text;
                    parent.Children.Add(tb);
                }
                break;
            }
        }
    }

    /// <summary>
    /// 把 GFM 管道表格渲染成真正的网格：列宽按内容长度分配权重，
    /// 表头加粗并带底色，单元格内仍支持粗体 / 链接 / 行内代码等行内语法。
    /// </summary>
    private static Control MakeTable(Table table, IBrush foreground, double fontSize)
    {
        var rows = table.OfType<TableRow>().ToList();
        if (rows.Count == 0) return new Border();

        var cellRows = rows.Select(r => r.OfType<TableCell>().ToList()).ToList();
        var columnCount = Math.Max(1, cellRows.Max(r => r.Count));

        // 用整数星级权重按内容视觉长度分配列宽：长文本列更宽，且不会把窄列挤成竖排
        var stars = new int[columnCount];
        for (var c = 0; c < columnCount; c++) stars[c] = 10;
        foreach (var cells in cellRows)
            for (var c = 0; c < cells.Count && c < columnCount; c++)
            {
                var length = VisualLength(CellText(cells[c]));
                stars[c] = Math.Max(stars[c], Math.Min(30, (int)Math.Max(10, length * 1.2)));
            }

        var borderBrush = Brush("BorderBrush", new SolidColorBrush(Color.FromArgb(255, 224, 230, 238)));
        var headerBrush = Brush("BackgroundElevatedBrush", new SolidColorBrush(Color.FromArgb(255, 243, 247, 252)));

        var alignments = new TextAlignment[columnCount];
        for (var c = 0; c < columnCount; c++) alignments[c] = TextAlignment.Left;
        if (table.ColumnDefinitions is { } definitions)
            for (var c = 0; c < Math.Min(columnCount, definitions.Count); c++)
                alignments[c] = definitions[c].Alignment switch
                {
                    TableColumnAlign.Center => TextAlignment.Center,
                    TableColumnAlign.Right => TextAlignment.Right,
                    _ => TextAlignment.Left
                };

        var columnDefinitions = new ColumnDefinitions();
        foreach (var star in stars)
            columnDefinitions.Add(new ColumnDefinition { Width = new GridLength(star, GridUnitType.Star) });
        var rowDefinitions = new RowDefinitions();
        for (var r = 0; r < rows.Count; r++)
            rowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var grid = new Grid { ColumnDefinitions = columnDefinitions, RowDefinitions = rowDefinitions };

        for (var r = 0; r < rows.Count; r++)
        {
            var isHeader = rows[r].IsHeader;
            var cells = cellRows[r];
            for (var c = 0; c < cells.Count && c < columnCount; c++)
            {
                var tb = NewTextBlock(fontSize - 0.5, foreground, FontStyle.Normal);
                tb.LineHeight = fontSize * 1.45;
                tb.TextAlignment = alignments[c];
                tb.VerticalAlignment = VerticalAlignment.Center;
                AddCellInlines(tb, cells[c], foreground, fontSize - 0.5, isHeader);

                var cellBorder = new Border
                {
                    BorderBrush = borderBrush,
                    BorderThickness = new Thickness(0, 0,
                        c == columnCount - 1 ? 0 : 1,
                        r == rows.Count - 1 ? 0 : 1),
                    Padding = new Thickness(10, 6),
                    Background = isHeader ? headerBrush : null,
                    Child = tb
                };
                Grid.SetRow(cellBorder, r);
                Grid.SetColumn(cellBorder, c);
                var span = Math.Max(1, cells[c].ColumnSpan);
                if (span > 1 && c + span <= columnCount)
                    Grid.SetColumnSpan(cellBorder, span);
                grid.Children.Add(cellBorder);
            }
        }

        return new Border
        {
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 6, 0, 6),
            ClipToBounds = true,
            Child = grid
        };
    }

    private static void AddCellInlines(TextBlock target, TableCell cell, IBrush foreground,
        double fontSize, bool bold)
    {
        var first = true;
        foreach (var block in cell)
        {
            if (block is not ParagraphBlock paragraph) continue;
            if (!first) AddRun(target, "\n", foreground, fontSize, bold, false, false);
            AddInlines(target, paragraph.Inline, foreground, fontSize, bold, false, false);
            first = false;
        }
    }

    private static string CellText(TableCell cell)
    {
        var sb = new StringBuilder();
        foreach (var block in cell)
            if (block is ParagraphBlock { Inline: not null } paragraph)
                foreach (var inline in paragraph.Inline)
                    if (inline is LiteralInline literal)
                        sb.Append(literal.Content.ToString());
        return sb.ToString();
    }

    /// <summary>粗略估算文本视觉宽度：CJK 全角按 1，ASCII 按 0.55。</summary>
    private static double VisualLength(string text)
    {
        var length = 0.0;
        foreach (var ch in text)
            length += ch >= 0x2E80 ? 1.0 : 0.55;
        return length;
    }

    private static Control MakeCodeBlock(string text, IBrush foreground, double fontSize)
    {
        var textBlock = new TextBlock
        {
            Text = text.TrimEnd('\n', '\r'),
            FontFamily = MonoFont,
            FontSize = fontSize - 1,
            Foreground = foreground,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = fontSize * 1.4
        };
        return new Border
        {
            Background = Brush("BackgroundElevatedBrush", new SolidColorBrush(Color.FromArgb(255, 244, 242, 236))),
            BorderBrush = Brush("BorderBrush", new SolidColorBrush(Color.FromArgb(255, 220, 220, 220))),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8),
            Child = textBlock
        };
    }

    private static TextBlock NewTextBlock(double fontSize, IBrush foreground, FontStyle style) => new()
    {
        FontSize = fontSize,
        Foreground = foreground,
        FontStyle = style,
        TextWrapping = TextWrapping.Wrap,
        LineHeight = fontSize * 1.6
    };

    private static void AddInlines(TextBlock target, ContainerInline? container, IBrush foreground,
        double fontSize, bool bold, bool italic, bool code)
    {
        if (container is null) return;
        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    AddRun(target, literal.Content.ToString(), foreground, fontSize, bold, italic, code);
                    break;
                case LineBreakInline:
                    AddRun(target, "\n", foreground, fontSize, bold, italic, code);
                    break;
                case CodeInline inlineCode:
                    AddRun(target, inlineCode.Content, foreground, fontSize - 1, bold, italic, true);
                    break;
                case EmphasisInline emphasis:
                {
                    var nextBold = bold || emphasis.DelimiterCount >= 2;
                    var nextItalic = italic || emphasis.DelimiterCount == 1;
                    AddInlines(target, emphasis, foreground, fontSize, nextBold, nextItalic, code);
                    break;
                }
                case LinkInline link:
                {
                    var linkBrush = Brush("BrandBrush", new SolidColorBrush(Color.FromArgb(255, 46, 93, 78)));
                    var before = target.Inlines.Count;
                    AddInlines(target, link, linkBrush, fontSize, bold, italic, code);
                    for (var i = before; i < target.Inlines.Count; i++)
                        if (target.Inlines[i] is Run run)
                            run.TextDecorations = TextDecorations.Underline;
                    break;
                }
                case ContainerInline nested:
                    AddInlines(target, nested, foreground, fontSize, bold, italic, code);
                    break;
                case HtmlInline html:
                    AddRun(target, html.Tag, foreground, fontSize, bold, italic, code);
                    break;
            }
        }
    }

    private static void AddRun(TextBlock target, string text, IBrush foreground, double fontSize,
        bool bold, bool italic, bool code)
    {
        if (string.IsNullOrEmpty(text)) return;
        var run = new Run(text)
        {
            Foreground = foreground,
            FontSize = fontSize,
            FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
            FontStyle = italic ? FontStyle.Italic : FontStyle.Normal
        };
        if (code)
        {
            run.FontFamily = MonoFont;
            var brush = Brush("AccentSoftBrush", new SolidColorBrush(Color.FromArgb(255, 245, 232, 220)));
            run.Background = brush;
        }
        target.Inlines.Add(run);
    }

    private static IBrush Brush(string key, IBrush fallback)
        => Application.Current?.FindResource(key) is IBrush brush ? brush : fallback;
}
