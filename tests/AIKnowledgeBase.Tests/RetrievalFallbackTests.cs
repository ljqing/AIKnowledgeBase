namespace AIKnowledgeBase.Tests;

using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Persistence;
using Xunit;

/// <summary>
/// 多级召回降级回归：放宽门槛把弱相关结果捞回来，但无关问题仍不能显示来源。
/// </summary>
public class RetrievalFallbackTests
{
    private const string DocumentContent = "机器学习模型需要大量训练数据，预算明细包含机票与住宿费用。";

    /// <summary>常规门槛 0.35 会落空、放宽门槛 0.15 能接住的长问句。</summary>
    private const string LongQuestion =
        "机器学习模型训练数据的相关说明资料以及项目立项审批流程与预算安排情况还有差旅报销标准";

    private static async Task<(SqliteDocumentStore Store, SqliteVectorStore Vectors, KnowledgeBase Kb, TextChunk Chunk)>
        SeedAsync(AppDbContext db)
    {
        var store = new SqliteDocumentStore(db);
        var vectors = new SqliteVectorStore(db);
        var kb = new KnowledgeBase { Name = "召回测试库" };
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
    public async Task WeakVectorSimilarity_RecoveredByRelaxedLadder()
    {
        using var db = new AppDbContext(":memory:");
        var (store, vectors, kb, chunk) = await SeedAsync(db);
        await vectors.UpsertAsync(new[] { chunk }, new[] { new float[] { 1, 0, 0 } }, CancellationToken.None);

        // 与文档向量余弦约 0.20：低于常规 0.35 门槛，高于放宽后的 0.15 门槛
        var retrieval = new RetrievalService(vectors, store,
            new FixedEmbedding(new float[] { 1f, 4.9f, 0f }), topK: 5);

        var result = await retrieval.RetrieveAsync("相关资料",
            new RetrievalScope { KnowledgeBaseIds = new[] { kb.Id } }, CancellationToken.None);

        Assert.Single(result);
        Assert.InRange(result[0].Score, RetrievalService.DefaultRelaxedMinScore,
            RetrievalService.DefaultVectorMinScore);
    }

    [Fact]
    public async Task LongQuestion_StrictMisses_RelaxedRecovers()
    {
        using var db = new AppDbContext(":memory:");
        var (store, vectors, kb, _) = await SeedAsync(db);
        var retrieval = new RetrievalService(vectors, store, embedding: null, topK: 5);
        var scope = new RetrievalScope { KnowledgeBaseIds = new[] { kb.Id } };

        // 先确认该问句的关键词分确实落在 (0.15, 0.35)，否则本用例前提不成立
        var rawScore = RetrievalService.Score(
            RetrievalService.Tokenize(LongQuestion),
            RetrievalService.Tokenize(DocumentContent));
        Assert.InRange(rawScore, RetrievalService.DefaultRelaxedMinScore,
            RetrievalService.DefaultKeywordMinScore);

        var strict = await retrieval.RetrieveAsync(LongQuestion,
            scope with { AllowFallback = false }, CancellationToken.None);
        var relaxed = await retrieval.RetrieveAsync(LongQuestion, scope, CancellationToken.None);

        Assert.Empty(strict);
        Assert.NotEmpty(relaxed);
    }

    [Fact]
    public async Task UnrelatedQuestion_RelaxedLadderStillReturnsEmpty()
    {
        using var db = new AppDbContext(":memory:");
        var (store, vectors, kb, _) = await SeedAsync(db);
        var retrieval = new RetrievalService(vectors, store, embedding: null, topK: 5);

        var result = await retrieval.RetrieveAsync("明天晚饭吃什么",
            new RetrievalScope { KnowledgeBaseIds = new[] { kb.Id } }, CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task FallbackDisabled_KeepsOldZeroHitBehavior()
    {
        using var db = new AppDbContext(":memory:");
        var (store, vectors, kb, _) = await SeedAsync(db);
        var retrieval = new RetrievalService(vectors, store, embedding: null, topK: 5);

        var result = await retrieval.RetrieveAsync(LongQuestion,
            new RetrievalScope { KnowledgeBaseIds = new[] { kb.Id }, AllowFallback = false },
            CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task MinScoreZero_KeepsAlwaysTopKBehavior()
    {
        using var db = new AppDbContext(":memory:");
        var (store, vectors, kb, chunk) = await SeedAsync(db);
        await vectors.UpsertAsync(new[] { chunk }, new[] { new float[] { 1, 0, 0 } }, CancellationToken.None);
        var retrieval = new RetrievalService(vectors, store,
            new FixedEmbedding(new float[] { 0, 1, 0 }), topK: 5);

        var result = await retrieval.RetrieveAsync("明天晚饭吃什么",
            new RetrievalScope { KnowledgeBaseIds = new[] { kb.Id }, MinScore = 0 },
            CancellationToken.None);

        Assert.Single(result);
    }

    [Fact]
    public void TrimQuery_RemovesPoliteAndQuestionWords()
    {
        var trimmed = RetrievalService.TrimQuery(
            "请帮我说明一下机器学习模型训练数据的资料有哪些呢？");

        Assert.DoesNotContain("帮我", trimmed);
        Assert.DoesNotContain("一下", trimmed);
        Assert.DoesNotContain("哪些", trimmed);
        Assert.DoesNotContain("？", trimmed);
        Assert.Contains("机器学习模型训练数据", trimmed);
    }

    private sealed class FixedEmbedding : IEmbeddingProvider
    {
        private readonly float[] _vector;
        public FixedEmbedding(float[] vector) => _vector = vector;
        public EmbeddingKind Kind => EmbeddingKind.Local;

        public Task<float[][]> EmbedAsync(IEnumerable<string> texts, CancellationToken ct)
            => Task.FromResult(texts.Select(_ => (float[])_vector.Clone()).ToArray());
    }
}
