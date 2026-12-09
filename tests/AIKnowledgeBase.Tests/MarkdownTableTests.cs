namespace AIKnowledgeBase.Tests;

using System.Linq;
using AIKnowledgeBase.Infrastructure.Parsing;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Xunit;

/// <summary>
/// 对话 Markdown 表格的解析回归测试。渲染层在 App 项目（Avalonia 控件），
/// 这里锁定「Markdig + UsePipeTables 能识别常见表格」这一前提，避免依赖升级后
/// UI 又退回显示竖线原文。
/// </summary>
public class MarkdownTableTests
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .Build();

    /// <summary>与渲染器一致：先规范化，再交给 Markdig 解析。</summary>
    private static MarkdownDocument Parse(string markdown)
        => Markdown.Parse(MarkdownTableNormalizer.Normalize(markdown), Pipeline);

    [Fact]
    public void ChineseTable_WithoutBlankLineAfterParagraph_IsParsedAsTable()
    {
        // 复现用户截图：标题文字后紧跟表头，无空行；分隔行也没有空格
        var md = "五、预算明细（人均，5天4晚）\n"
                 + "| 项目 | 估算 |\n"
                 + "|---|---|\n"
                 + "| 往返机票 | 1500-2800 |\n"
                 + "| 酒店（4晚，双人分摊） | 800-1400 |\n"
                 + "| 门票（冰雪大世界+索菲亚+其他） | 400-600 |";

        var doc = Parse(md);
        var table = Assert.IsType<Table>(Assert.Single(doc.Where(b => b is Table)));
        var rows = table.OfType<TableRow>().ToList();

        Assert.Equal(4, rows.Count); // 表头 1 行 + 数据 3 行，分隔行不产生 TableRow
        Assert.True(rows[0].IsHeader);
        Assert.All(rows, r => Assert.Equal(2, r.OfType<TableCell>().Count()));
        Assert.Contains("往返机票", CellText(rows[1].OfType<TableCell>().First()));
    }

    [Fact]
    public void ColumnAlignments_AreParsedFromDelimiterRow()
    {
        var doc = Parse("| 左 | 中 | 右 |\n|:---|:---:|---:|\n| a | b | c |");
        var table = Assert.IsType<Table>(Assert.Single(doc.Where(b => b is Table)));

        // Markdig 会为末尾竖线多生成一个空列定义，渲染时按实际列数取前 N 个即可
        Assert.True(table.ColumnDefinitions.Count >= 3);
        Assert.Equal(TableColumnAlign.Left, table.ColumnDefinitions[0].Alignment);
        Assert.Equal(TableColumnAlign.Center, table.ColumnDefinitions[1].Alignment);
        Assert.Equal(TableColumnAlign.Right, table.ColumnDefinitions[2].Alignment);
    }

    [Fact]
    public void InlineFormattingInsideCell_IsPreserved()
    {
        var doc = Parse("| 名称 | 值 |\n|---|---|\n| **加粗** | `代码` |");
        var table = Assert.IsType<Table>(Assert.Single(doc.Where(b => b is Table)));
        var cells = table.OfType<TableRow>().Last().OfType<TableCell>().ToList();

        var firstParagraph = Assert.IsType<ParagraphBlock>(cells[0].First());
        Assert.Contains(firstParagraph.Inline!, i => i is EmphasisInline);
        var secondParagraph = Assert.IsType<ParagraphBlock>(cells[1].First());
        Assert.Contains(secondParagraph.Inline!, i => i is CodeInline);
    }

    [Fact]
    public void PlainTextContainingPipes_IsNotMistakenForTable()
    {
        var doc = Parse("选项 A | 选项 B，请自行选择。\n这是一段普通说明文字。");
        Assert.DoesNotContain(doc, b => b is Table);
    }

    [Fact]
    public void Normalize_IsWhatMakesTableAfterParagraphWork()
    {
        const string md = "五、预算明细（人均，5天4晚）\n| 项目 | 估算 |\n|---|---|\n| 机票 | 1500 |";

        // 原始文本（无空行）确实解析不出表格 —— 这正是截图里显示竖线原文的原因
        Assert.DoesNotContain(Markdown.Parse(md, Pipeline), b => b is Table);
        // 规范化后成为独立块
        Assert.Contains(Parse(md), b => b is Table);
    }

    [Fact]
    public void Normalize_DoesNotBreakCodeFence()
    {
        const string md = "示例代码：\n```text\n| a | b |\n|---|---|\n| 1 | 2 |\n```\n表格：\n| 名称 | 值 |\n|---|---|\n| x | 1 |";
        var normalized = MarkdownTableNormalizer.Normalize(md);

        // 围栏内的竖线行前不应插入空行，围栏外的表格前应当补空行
        Assert.Contains("```text\n| a | b |", normalized);
        Assert.Contains("表格：\n\n| 名称 | 值 |", normalized);
        Assert.Contains(Parse(md), b => b is Table);
    }

    [Fact]
    public void Normalize_DoesNotDuplicateExistingBlankLine()
    {
        const string md = "说明\n\n| 名称 | 值 |\n|---|---|\n| x | 1 |";
        Assert.Equal(md, MarkdownTableNormalizer.Normalize(md));
    }

    [Fact]
    public void BareHeaderTable_WithoutLeadingPipe_IsRecognized()
    {
        var doc = Parse("预算明细\n项目 | 估算\n---|---\n机票 | 1500");
        Assert.Contains(doc, b => b is Table);
    }

    /// <summary>
    /// 复现用户截图：表格最后一行紧贴 ---（水平分割线）且没有空行时，
    /// CommonMark 会把 --- 当作 Setext 标题下划线，把整张表格吞成标题块。
    /// 规范化必须在表格块结束后补空行。
    /// </summary>
    [Fact]
    public void TableImmediatelyFollowedByThematicBreak_IsParsedAsTable()
    {
        var md = "| 项目 | 估算 |\n|---|---|\n| 往返机票 | 1500-2800 |\n---\n## 六、清单";
        var doc = Parse(md);

        var table = Assert.IsType<Table>(Assert.Single(doc.Where(b => b is Table)));
        Assert.Equal(2, table.OfType<TableRow>().Count());
        Assert.Contains(doc, b => b is ThematicBreakBlock);
    }

    /// <summary>真实回答片段：列表 + --- + 标题 + 无空行表格 + --- + 下一节标题。</summary>
    [Fact]
    public void RealWorldBudgetTable_AfterHeadingAndBeforeThematicBreak_IsParsedAsTable()
    {
        var md = "- 下午航班返长沙\n---\n"
                 + "## 五、预算明细（人均，5天4晚）\n"
                 + "| 项目 | 估算 |\n|---|---|\n"
                 + "| 往返机票 | 1500–2800 |\n"
                 + "| 酒店（4晚，双人分摊） | 800–1400 |\n"
                 + "| **合计** | **约 4000–6900 元** |\n"
                 + "---\n## 六、冬季哈尔滨必备清单";
        var doc = Parse(md);

        var table = Assert.IsType<Table>(Assert.Single(doc.Where(b => b is Table)));
        Assert.Equal(4, table.OfType<TableRow>().Count());
        Assert.DoesNotContain(doc, b => b is HeadingBlock h && h.HeaderChar == '\0'); // 未被 Setext 吞掉
    }

    private static string CellText(Block cell)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var block in ((Markdig.Syntax.ContainerBlock)cell))
            if (block is ParagraphBlock { Inline: not null } paragraph)
                foreach (var inline in paragraph.Inline)
                    if (inline is LiteralInline literal)
                        sb.Append(literal.Content.ToString());
        return sb.ToString();
    }
}
