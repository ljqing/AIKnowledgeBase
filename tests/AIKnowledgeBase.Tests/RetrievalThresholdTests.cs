namespace AIKnowledgeBase.Tests;

using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Persistence;
using Xunit;

/// <summary>
/// 回归：无关问题不应命中知识库，否则回答会错误地显示"来源"。
/// </summary>
public class RetrievalThresholdTests
{
    private const string DocumentContent = "机器学习模型需要大量训练数据。";
    private const string UnrelatedQuestion = "明天晚饭吃什么";

    private static async Task<(SqliteDocumentStore Store, SqliteVectorStore Vectors, KnowledgeBase Kb, TextChunk Chunk)>
        SeedAsync(AppDbContext db)
    {
        var store = new SqliteDocumentStore(db);
        var vectors = new SqliteVectorStore(db);
        var kb = new KnowledgeBase { Name = "门槛测试库" };
        await store.CreateKnowledgeBaseAsync(kb, CancellationToken.None);

        var doc = new Document { KnowledgeBaseId = kb.Id, FileName = "kb.txt", FilePath = "kb.txt" };
        await store.CreateDocumentAsync(doc, CancellationToken.None);

        var chunk = new TextChunk
        {
            DocumentId = doc.Id,
            KnowledgeBaseId = kb.Id,
            Content = DocumentContent,
            DocumentName = "kb.txt",
            SourceLocation = "段落 1"
        };
        await store.ReplaceChunksAsync(doc.Id, kb.Id, new[] { chunk }, CancellationToken.None);
        return (store, vectors, kb, chunk);
    }

    [Fact]
    public async Task KeywordRetrieval_UnrelatedQuestion_ReturnsNoSource()
    {
        using var db = new AppDbContext(":memory:");
        var (store, vectors, kb, _) = await SeedAsync(db);
        var retrieval = new RetrievalService(vectors, store, embedding: null, topK: 5);

        var result = await retrieval.RetrieveAsync(UnrelatedQuestion,
            new RetrievalScope { KnowledgeBaseIds = new[] { kb.Id } }, CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task KeywordRetrieval_RelatedQuestion_StillReturnsSource()
    {
        using var db = new AppDbContext(":memory:");
        var (store, vectors, kb, _) = await SeedAsync(db);
        var retrieval = new RetrievalService(vectors, store, embedding: null, topK: 5);

        var result = await retrieval.RetrieveAsync("机器学习模型训练数据",
            new RetrievalScope { KnowledgeBaseIds = new[] { kb.Id } }, CancellationToken.None);

        Assert.NotEmpty(result);
    }

    [Fact]
    public async Task VectorRetrieval_OrthogonalQuery_ReturnsNoSource()
    {
        using var db = new AppDbContext(":memory:");
        var (store, vectors, kb, chunk) = await SeedAsync(db);
        await vectors.UpsertAsync(new[] { chunk }, new[] { new float[] { 1, 0, 0 } }, CancellationToken.None);
        var retrieval = new RetrievalService(vectors, store,
            new FixedEmbedding(new float[] { 0, 1, 0 }), topK: 5);

        var result = await retrieval.RetrieveAsync(UnrelatedQuestion,
            new RetrievalScope { KnowledgeBaseIds = new[] { kb.Id } }, CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task VectorRetrieval_IdenticalQuery_ReturnsSource()
    {
        using var db = new AppDbContext(":memory:");
        var (store, vectors, kb, chunk) = await SeedAsync(db);
        await vectors.UpsertAsync(new[] { chunk }, new[] { new float[] { 1, 0, 0 } }, CancellationToken.None);
        var retrieval = new RetrievalService(vectors, store,
            new FixedEmbedding(new float[] { 1, 0, 0 }), topK: 5);

        var result = await retrieval.RetrieveAsync("机器学习模型训练数据",
            new RetrievalScope { KnowledgeBaseIds = new[] { kb.Id } }, CancellationToken.None);

        Assert.NotEmpty(result);
    }

    [Fact]
    public void Citable_FiltersOutRelaxedFallbackHits()
    {
        // 降级召回（0.15）的弱命中可作模型参考，但不够格展示为"来源"。
        var docId = Guid.NewGuid();
        var kbId = Guid.NewGuid();
        var weak = new SearchResult
        {
            Score = RetrievalService.DefaultRelaxedMinScore,
            Chunk = new TextChunk { Id = Guid.NewGuid(), DocumentId = docId, KnowledgeBaseId = kbId, Content = "弱相关片段" }
        };
        var strong = new SearchResult
        {
            Score = RetrievalService.CitationMinScore,
            Chunk = new TextChunk { Id = Guid.NewGuid(), DocumentId = docId, KnowledgeBaseId = kbId, Content = "强相关片段" }
        };

        var citable = RetrievalService.Citable(new[] { weak, strong });

        Assert.Single(citable);
        Assert.Equal("强相关片段", citable[0].Chunk.Content);
    }

    [Fact]
    public async Task MinScoreZero_RestoresAlwaysTopKBehavior()
    {
        using var db = new AppDbContext(":memory:");
        var (store, vectors, kb, chunk) = await SeedAsync(db);
        await vectors.UpsertAsync(new[] { chunk }, new[] { new float[] { 1, 0, 0 } }, CancellationToken.None);
        var retrieval = new RetrievalService(vectors, store,
            new FixedEmbedding(new float[] { 0, 1, 0 }), topK: 5);

        // 显式把门槛设为 0，即使余弦相似度为 0 也保留（旧行为）
        var result = await retrieval.RetrieveAsync(UnrelatedQuestion,
            new RetrievalScope { KnowledgeBaseIds = new[] { kb.Id }, MinScore = 0 }, CancellationToken.None);

        Assert.Single(result);
    }

    private sealed class FixedEmbedding : IEmbeddingProvider
    {
        private readonly float[] _vector;
        public FixedEmbedding(float[] vector) => _vector = vector;
        public EmbeddingKind Kind => EmbeddingKind.Local;

        public Task<float[][]> EmbedAsync(IEnumerable<string> texts, CancellationToken ct) =>
            Task.FromResult(texts.Select(_ => (float[])_vector.Clone()).ToArray());
    }
}
