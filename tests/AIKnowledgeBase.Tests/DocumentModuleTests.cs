namespace AIKnowledgeBase.Tests;

using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Parsing;
using AIKnowledgeBase.Infrastructure.Persistence;
using Xunit;

public class DocumentModuleTests
{
    #region TextChunker

    [Fact]
    public void Chunker_ShortText_ProducesOneChunk()
    {
        var parser = new CompositeDocumentParser();
        var doc = new ParsedDocument
        {
            FileName = "a.txt",
            FullText = "这是一段简短文本。",
            Blocks = new[] { new SourceBlock { Text = "这是一段简短文本。", Location = "段落 1" } }
        };

        var chunks = new TextChunker().Chunk(doc, new ChunkOptions { MaxTokens = 512, OverlapTokens = 50 });

        Assert.Single(chunks);
        Assert.Equal("段落 1", chunks[0].SourceLocation);
        Assert.Equal("a.txt", chunks[0].DocumentName);
        Assert.True(chunks[0].TokenCount > 0);
    }

    [Fact]
    public void Chunker_LongText_ProducesMultipleChunksWithOverlap()
    {
        var text = string.Concat(Enumerable.Range(0, 60).Select(i => $"第{i}句内容介绍知识点。"));
        var doc = new ParsedDocument
        {
            FileName = "long.txt",
            FullText = text,
            Blocks = new[] { new SourceBlock { Text = text, Location = "段落 1" } }
        };

        var chunks = new TextChunker().Chunk(doc, new ChunkOptions { MaxTokens = 50, OverlapTokens = 10 });

        Assert.True(chunks.Count > 1, "长文本应切为多块");
        Assert.All(chunks, c => Assert.False(string.IsNullOrWhiteSpace(c.Content)));
    }

    #endregion

    #region Parser

    [Fact]
    public async Task Parser_ParsesTxtWithParagraphLocations()
    {
        var path = Path.Combine(Path.GetTempPath(), $"kb-test-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(path, "第一段文本。\n\n第二段文本。");
        try
        {
            var parsed = await new CompositeDocumentParser().ParseAsync(path, CancellationToken.None);
            Assert.Equal(2, parsed.Blocks.Count);
            Assert.Equal("段落 1", parsed.Blocks[0].Location);
            Assert.Contains("第一段", parsed.FullText);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Parser_ParsesMarkdownWithHeadingLocation()
    {
        var path = Path.Combine(Path.GetTempPath(), $"kb-test-{Guid.NewGuid():N}.md");
        await File.WriteAllTextAsync(path, "# 章节标题\n\n这是章节正文内容。");
        try
        {
            var parsed = await new CompositeDocumentParser().ParseAsync(path, CancellationToken.None);
            Assert.NotEmpty(parsed.Blocks);
            Assert.All(parsed.Blocks.Where(b => b.Location is not null),
                b => Assert.Contains("章节标题", b.Location!));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Parser_RejectsUnsupportedExtension()
    {
        Assert.False(new CompositeDocumentParser().CanParse(".xyz"));
        Assert.True(new CompositeDocumentParser().CanParse(".pdf"));
        Assert.True(new CompositeDocumentParser().CanParse(".DOCX"));
    }

    #endregion

    #region VectorStore

    [Fact]
    public void VectorStore_SerializeRoundTrip()
    {
        var vector = new float[] { 0.1f, 0.5f, -0.3f, 1.2f };
        var blob = SqliteVectorStore.Serialize(vector);
        var restored = SqliteVectorStore.Deserialize(blob);
        Assert.Equal(vector.Length, restored.Length);
        for (var i = 0; i < vector.Length; i++)
            Assert.InRange(restored[i], vector[i] - 1e-6, vector[i] + 1e-6);
    }

    [Fact]
    public void VectorStore_CosineSimilarity_IdenticalAndOrthogonal()
    {
        var a = new float[] { 1, 0, 0 };
        Assert.Equal(1f, SqliteVectorStore.CosineSimilarity(a, new float[] { 1, 0, 0 }), 4);
        Assert.Equal(0f, SqliteVectorStore.CosineSimilarity(a, new float[] { 0, 1, 0 }), 4);
    }

    #endregion

    #region Indexing + Retrieval 端到端（关键词降级）

    [Fact]
    public async Task Indexing_ThenKeywordRetrieval_FindsDocument()
    {
        using var db = new AppDbContext(":memory:");
        var store = new SqliteDocumentStore(db);
        var vectors = new SqliteVectorStore(db);
        var indexing = new IndexingService(
            new CompositeDocumentParser(), new TextChunker(), store, vectors,
            embedding: null, // 不配 Embedding，强制走关键词检索降级
            options: new ChunkOptions { MaxTokens = 512, OverlapTokens = 50 });
        var retrieval = new RetrievalService(vectors, store, embedding: null, topK: 3);

        var kb = new KnowledgeBase { Name = "测试库" };
        await store.CreateKnowledgeBaseAsync(kb, CancellationToken.None);

        var path = Path.Combine(Path.GetTempPath(), $"kb-e2e-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(path, "人工智能伦理准则包括公平性、透明性与隐私保护。\n\n机器学习模型需要大量训练数据。");
        try
        {
            var doc = await indexing.IndexAsync(path, kb.Id, ct: CancellationToken.None);
            Assert.Equal(DocumentStatus.Indexed, doc.Status);
            Assert.Equal(2, doc.ChunkCount);

            var result = await retrieval.RetrieveAsync("人工智能伦理",
                new RetrievalScope { KnowledgeBaseIds = new[] { kb.Id }, TopK = 3 }, CancellationToken.None);
            Assert.NotEmpty(result);
            Assert.Contains("人工智能", result[0].Chunk.Content);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Reindex_FinallyRebuildsChunksEvenWhenHashUnchanged()
    {
        using var db = new AppDbContext(":memory:");
        var store = new SqliteDocumentStore(db);
        var vectors = new SqliteVectorStore(db);
        var indexing = new IndexingService(
            new CompositeDocumentParser(), new TextChunker(), store, vectors,
            embedding: null, options: new ChunkOptions { MaxTokens = 512, OverlapTokens = 50 });

        var kb = new KnowledgeBase { Name = "重建索引测试库" };
        await store.CreateKnowledgeBaseAsync(kb, CancellationToken.None);

        var path = Path.Combine(Path.GetTempPath(), $"kb-reindex-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(path, "人工智能伦理准则包括公平性、透明性与隐私保护。\n\n机器学习模型需要大量训练数据。");
        try
        {
            var doc = await indexing.IndexAsync(path, kb.Id, ct: CancellationToken.None);
            Assert.Equal(DocumentStatus.Indexed, doc.Status);
            Assert.NotEmpty(await store.ListChunksAsync(kb.Id, CancellationToken.None));

            await indexing.ReindexAsync(doc, ct: CancellationToken.None);

            // 重建索引会先清空分块，必须强制重新切分并写回，否则检索永远为空
            var chunks = await store.ListChunksAsync(kb.Id, CancellationToken.None);
            Assert.NotEmpty(chunks);
            Assert.Contains(chunks, c => c.Content.Contains("人工智能"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task DocumentStore_CascadeDelete_RemovesChunks()
    {
        using var db = new AppDbContext(":memory:");
        var store = new SqliteDocumentStore(db);
        var kb = new KnowledgeBase { Name = "库" };
        await store.CreateKnowledgeBaseAsync(kb, CancellationToken.None);

        var doc = new Document { KnowledgeBaseId = kb.Id, FileName = "a.txt", FilePath = "a.txt" };
        await store.CreateDocumentAsync(doc, CancellationToken.None);
        var chunk = new TextChunk
        {
            DocumentId = doc.Id, KnowledgeBaseId = kb.Id, Content = "内容", DocumentName = "a.txt"
        };
        await store.ReplaceChunksAsync(doc.Id, kb.Id, new[] { chunk }, CancellationToken.None);
        Assert.Single(await store.ListChunksAsync(kb.Id, CancellationToken.None));

        await store.DeleteDocumentAsync(doc.Id, CancellationToken.None);
        Assert.Empty(await store.ListChunksAsync(kb.Id, CancellationToken.None));
    }

    #endregion
}
