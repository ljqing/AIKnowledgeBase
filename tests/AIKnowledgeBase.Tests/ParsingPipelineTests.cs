namespace AIKnowledgeBase.Tests;

using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Parsing;
using AIKnowledgeBase.Infrastructure.Persistence;
using Xunit;

/// <summary>
/// 解析 → 清洗 → 切分 → 关键词索引这条链路的回归测试。
/// 每个断言对应一处真实缺陷：版权噪声入库、垃圾文本层被当正文、
/// 中文块超 token 上限被静默截断、句末回退后跳字、关键词检索全表扫描。
/// </summary>
public class ParsingPipelineTests
{
    #region TextNormalizer

    [Fact]
    public void Normalize_RemovesSpacesBetweenCjkButKeepsAroundLatin()
    {
        var text = TextNormalizer.Normalize("数学 数学  三年级 第 3 页");

        Assert.Contains("数学数学", text);
        // 汉字与数字之间的空格保留：粘起来会把「第 3 页」写坏
        Assert.Contains("第 3 页", text);
    }

    [Fact]
    public void Normalize_DropsControlAndPrivateUseCharacters()
    {
        var text = TextNormalizer.Normalize("正文\u0001内容\uE000保留");

        Assert.Equal("正文内容保留", text);
    }

    [Fact]
    public void Normalize_CollapsesBlankLinesButKeepsParagraphBreak()
    {
        var text = TextNormalizer.Normalize("第一段。\n\n\n\n第二段。");

        Assert.Equal("第一段。\n\n第二段。", text);
    }

    [Fact]
    public void IsUsableText_RejectsFragmentaryTextLayer()
    {
        // 教材页文本层只剩页脚残字，属于"伪文本"，应交给 OCR 而不是当正文
        Assert.False(TextNormalizer.IsUsableText("附页109", out var meaningful));
        Assert.True(meaningful < 12);
    }

    [Fact]
    public void IsUsableText_AcceptsNormalParagraph()
    {
        Assert.True(TextNormalizer.IsUsableText(
            "测量并计算长方形和正方形的周长，继续研究它们的面积。", out var meaningful));
        Assert.True(meaningful >= 12);
    }

    [Fact]
    public void LooksLikeMetadata_DetectsCopyrightPage()
    {
        var copyright = "版权所有 违者必究\n责任编辑：周小川\n出版发行：人民教育出版社\n定价：　　元\n绿色印刷产品";
        Assert.True(TextNormalizer.LooksLikeMetadata(copyright));
    }

    [Fact]
    public void LooksLikeMetadata_KeepsBodyText()
    {
        var body = "本单元学习两位数乘两位数。先用估算判断结果是否合理，再列竖式计算，最后验算。";
        Assert.False(TextNormalizer.LooksLikeMetadata(body));
    }

    [Theory]
    [InlineData("附页109")]
    [InlineData("114统编版")]
    [InlineData("   ")]
    public void IsFragment_DropsPageFooterRemnants(string text)
    {
        Assert.True(TextNormalizer.IsFragment(text));
    }

    [Theory]
    [InlineData("请你算一算。")]          // 是一句话，含句末标点
    [InlineData("分数的初步认识")]        // 纯中文小标题，短但有效
    [InlineData("Hello world")]           // 英文短块是有效内容
    [InlineData("Chapter 1")]
    [InlineData("Unit 3")]
    [InlineData("100")]                   // 纯数字块
    [InlineData("第1课")]                 // 序号标题
    [InlineData("10的认识")]
    public void IsFragment_KeepsShortButMeaningfulText(string text)
    {
        Assert.False(TextNormalizer.IsFragment(text));
    }

    [Fact]
    public async Task Parser_KeepsShortEnglishBlocks()
    {
        var path = Path.Combine(Path.GetTempPath(), $"kb-en-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(path, "Hello world\n\nChapter 1");
        try
        {
            var parsed = await new CompositeDocumentParser().ParseAsync(path, CancellationToken.None);

            Assert.Equal(2, parsed.Blocks.Count);
            Assert.Contains("Hello world", parsed.FullText);
            Assert.Contains("Chapter 1", parsed.FullText);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task PdfParser_KeepsWordSpacesAndContentDigits()
    {
        var path = Path.Combine(Path.GetTempPath(), $"kb-pdf-{Guid.NewGuid():N}.pdf");
        try
        {
            var builder = new UglyToad.PdfPig.Writer.PdfDocumentBuilder();
            var font = builder.AddStandard14Font(
                UglyToad.PdfPig.Fonts.Standard14Fonts.Standard14Font.Helvetica);
            var page1 = builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
            page1.AddText("Hello world this is page one",
                12, new UglyToad.PdfPig.Core.PdfPoint(50, 700), font);
            var page2 = builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
            page2.AddText("2 apples are on the table",
                12, new UglyToad.PdfPig.Core.PdfPoint(50, 700), font);
            page2.AddText("Body text continues for page two.",
                12, new UglyToad.PdfPig.Core.PdfPoint(50, 650), font);
            var page3 = builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
            page3.AddText("More content for the third page here.",
                12, new UglyToad.PdfPig.Core.PdfPoint(50, 700), font);
            page3.AddText("3 + 4 = 7",
                12, new UglyToad.PdfPig.Core.PdfPoint(50, 650), font);
            await File.WriteAllBytesAsync(path, builder.Build());

            var parsed = await new CompositeDocumentParser().ParseAsync(path, CancellationToken.None);

            // 行内取词按空格拼接：英文词间不能粘成一个词
            Assert.Contains("Hello world this is page one", parsed.FullText);
            // 页首/内容里的开头数字不能被当成页码剥掉
            Assert.Contains("2 apples are on the table", parsed.FullText);
            // 算式末行不能被当成"行尾页码"删掉结果数字
            Assert.Contains("3 + 4 = 7", parsed.FullText);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Parser_DropsFragmentBlocksAndKeepsFullTextInSync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"kb-frag-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(path, "正常的正文段落，讲清楚一个知识点。\n\n附页109");
        try
        {
            var parsed = await new CompositeDocumentParser().ParseAsync(path, CancellationToken.None);

            Assert.Single(parsed.Blocks);
            Assert.DoesNotContain("附页109", parsed.FullText);
        }
        finally { File.Delete(path); }
    }

    #endregion

    #region TextChunker

    [Fact]
    public void Chunker_NeverExceedsTokenLimit_ForPureChinese()
    {
        // 旧实现按字符窗口 768 切分，纯中文一块 768 token 会被分词器截断丢掉 1/3
        var text = new string('字', 1500);
        var doc = Doc(text);

        var chunks = new TextChunker().Chunk(doc, new ChunkOptions { MaxTokens = 512, OverlapTokens = 50 });

        Assert.All(chunks, c => Assert.InRange(c.TokenCount, 1, 512));
    }

    [Fact]
    public void Chunker_CoversEveryCharacter_WhenSentenceBoundaryTrims()
    {
        // 旧实现句末回退后仍按 end-overlap 算下一块起点，中间文字被跳过
        var rng = new Random(11);
        var text = string.Concat(Enumerable.Range(0, 2000)
            .Select(i => (i > 0 && i % 25 == 0 ? "。" : "") + (char)('一' + rng.Next(0, 2000))));
        var doc = Doc(text);

        var chunks = new TextChunker().Chunk(doc, new ChunkOptions { MaxTokens = 512, OverlapTokens = 50 });

        Assert.True(chunks.Count > 1);
        var covered = new bool[text.Length];
        var from = 0;
        foreach (var chunk in chunks)
        {
            var idx = text.IndexOf(chunk.Content, from, StringComparison.Ordinal);
            Assert.True(idx >= 0, "分块内容必须能在原文中定位，否则就是拼错了");
            for (var i = idx; i < idx + chunk.Content.Length; i++) covered[i] = true;
            from = idx + 1;
        }
        Assert.All(Enumerable.Range(0, text.Length), i => Assert.True(covered[i], $"第 {i} 个字符没有被任何分块覆盖"));
    }

    [Fact]
    public void Chunker_MergesTinyFragmentIntoNeighbourWithSameLocation()
    {
        var blocks = new[]
        {
            new SourceBlock { Text = "这是一个完整的句子，用来凑够最小 token 数的正文内容。", Location = "第 1 页" },
            new SourceBlock { Text = "附页", Location = "第 1 页" }
        };
        var doc = new ParsedDocument
        {
            FileName = "a.txt",
            FullText = string.Join("\n\n", blocks.Select(b => b.Text)),
            Blocks = blocks
        };

        var chunks = new TextChunker().Chunk(doc, new ChunkOptions { MaxTokens = 512, MinTokens = 8 });

        Assert.Single(chunks);
        Assert.Contains("附页", chunks[0].Content);
    }

    [Fact]
    public void Chunker_DoesNotMergeAcrossDifferentLocations()
    {
        var blocks = new[]
        {
            new SourceBlock { Text = "第一页的完整正文内容，足够长到不会被当成碎片。", Location = "第 1 页" },
            new SourceBlock { Text = "附页", Location = "第 9 页" }
        };
        var doc = new ParsedDocument
        {
            FileName = "a.txt",
            FullText = string.Join("\n\n", blocks.Select(b => b.Text)),
            Blocks = blocks
        };

        var chunks = new TextChunker().Chunk(doc, new ChunkOptions { MaxTokens = 512, MinTokens = 8 });

        // 位置是引用凭据，跨页合并会让引用指错页
        Assert.Equal(2, chunks.Count);
        Assert.Equal("第 9 页", chunks[1].SourceLocation);
    }

    #endregion

    #region FTS 关键词索引

    [Fact]
    public void FtsIndex_IsCreatedWithTokenizer()
    {
        using var db = new AppDbContext(":memory:");

        Assert.True(db.KeywordIndexAvailable);
    }

    [Fact]
    public async Task Store_WritesFtsRowsThatMatchChineseBigrams()
    {
        using var db = new AppDbContext(":memory:");
        var store = new SqliteDocumentStore(db);
        var kb = new KnowledgeBase { Name = "库" };
        await store.CreateKnowledgeBaseAsync(kb, CancellationToken.None);
        var doc = new Document { KnowledgeBaseId = kb.Id, FileName = "a.txt", FilePath = "a.txt" };
        await store.CreateDocumentAsync(doc, CancellationToken.None);

        var chunk = new TextChunk
        {
            DocumentId = doc.Id,
            KnowledgeBaseId = kb.Id,
            Content = "人工智能伦理准则包括公平性与隐私保护。",
            DocumentName = "a.txt"
        };
        await store.ReplaceChunksAsync(doc.Id, kb.Id, new[] { chunk }, CancellationToken.None);

        var match = TextTokenizer.BuildMatchQuery("人工智能");
        Assert.NotNull(match);
        var hits = await store.SearchChunksByKeywordsAsync(match!, kb.Id, 10, CancellationToken.None);

        Assert.NotNull(hits);
        Assert.Single(hits!);
        Assert.Equal(chunk.Id, hits![0].Id);
    }

    [Fact]
    public async Task Store_DeletingChunksAlsoDropsFtsRows()
    {
        using var db = new AppDbContext(":memory:");
        var store = new SqliteDocumentStore(db);
        var kb = new KnowledgeBase { Name = "库" };
        await store.CreateKnowledgeBaseAsync(kb, CancellationToken.None);
        var doc = new Document { KnowledgeBaseId = kb.Id, FileName = "a.txt", FilePath = "a.txt" };
        await store.CreateDocumentAsync(doc, CancellationToken.None);
        var chunk = new TextChunk
        {
            DocumentId = doc.Id, KnowledgeBaseId = kb.Id, Content = "机器学习模型需要训练数据。", DocumentName = "a.txt"
        };
        await store.ReplaceChunksAsync(doc.Id, kb.Id, new[] { chunk }, CancellationToken.None);

        await store.DeleteChunksAsync(doc.Id, CancellationToken.None);

        var hits = await store.SearchChunksByKeywordsAsync(
            TextTokenizer.BuildMatchQuery("机器学习")!, null, 10, CancellationToken.None);
        Assert.Empty(hits!);
    }

    [Fact]
    public async Task Store_RebuildsFtsWhenChunksWereWrittenBeforeIndexExisted()
    {
        using var db = new AppDbContext(":memory:");
        var store = new SqliteDocumentStore(db);
        var kb = new KnowledgeBase { Name = "库" };
        await store.CreateKnowledgeBaseAsync(kb, CancellationToken.None);
        var doc = new Document { KnowledgeBaseId = kb.Id, FileName = "a.txt", FilePath = "a.txt" };
        await store.CreateDocumentAsync(doc, CancellationToken.None);

        // 模拟历史库：直接写 Chunks、不写 FTS（清空索引表即等价）
        var chunk = new TextChunk
        {
            DocumentId = doc.Id, KnowledgeBaseId = kb.Id, Content = "向量检索与关键词检索的融合策略。", DocumentName = "a.txt"
        };
        await store.ReplaceChunksAsync(doc.Id, kb.Id, new[] { chunk }, CancellationToken.None);
        await using (var clear = db.Connection.CreateCommand())
        {
            clear.CommandText = "DELETE FROM ChunksFts;";
            clear.ExecuteNonQuery();
        }

        var hits = await store.SearchChunksByKeywordsAsync(
            TextTokenizer.BuildMatchQuery("关键词检索")!, kb.Id, 10, CancellationToken.None);

        Assert.NotNull(hits);
        Assert.Single(hits!);
    }

    [Fact]
    public void MatchQuery_DropsSingleCharactersWhenBigramsExist()
    {
        var query = TextTokenizer.BuildMatchQuery("人工智能");

        Assert.NotNull(query);
        Assert.DoesNotContain("\"人\"", query);
        Assert.Contains("\"人工\"", query);
    }

    [Fact]
    public void MatchQuery_SamplesEvenlySoLongQuestionsKeepTailTokens()
    {
        var chars = Enumerable.Range(0x4E00, 60).Select(i => (char)i).ToArray();
        var query = TextTokenizer.BuildMatchQuery(string.Concat(chars));

        Assert.NotNull(query);
        var parts = query!.Split(" OR ");
        Assert.Equal(32, parts.Length);
        var lastBigram = new string(new[] { chars[58], chars[59] });
        Assert.Contains("\"" + lastBigram + "\"", parts);
    }

    #endregion

    private static ParsedDocument Doc(string text) => new()
    {
        FileName = "a.txt",
        FullText = text,
        Blocks = new[] { new SourceBlock { Text = text, Location = "第 1 页" } }
    };
}