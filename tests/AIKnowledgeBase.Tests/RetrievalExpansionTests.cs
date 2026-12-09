namespace AIKnowledgeBase.Tests;

using System.Text;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Persistence;
using Xunit;

/// <summary>检索升级回归：MQE/HyDE 扩展、RRF 融合、门槛与去重。</summary>
public class RetrievalExpansionTests
{
    private sealed class StubEngine : IInferenceEngine
    {
        private readonly string _text;
        public StubEngine(string text) => _text = text;
        public EngineKind Kind => EngineKind.Online;

        public async IAsyncEnumerable<string> GenerateAsync(ChatRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var chunk in Split(_text, 8))
            {
                ct.ThrowIfCancellationRequested();
                yield return chunk;
                await Task.Yield();
            }
        }

        private static IEnumerable<string> Split(string s, int n)
        {
            for (var i = 0; i < s.Length; i += n)
                yield return s.Substring(i, Math.Min(n, s.Length - i));
        }
    }

    private static async Task<(SqliteDocumentStore Store, SqliteVectorStore Vectors, KnowledgeBase Kb)>
        SeedAsync(AppDbContext db)
    {
        var store = new SqliteDocumentStore(db);
        var vectors = new SqliteVectorStore(db);
        var kb = new KnowledgeBase { Name = "扩展检索库" };
        await store.CreateKnowledgeBaseAsync(kb, CancellationToken.None);
        var doc = new Document { KnowledgeBaseId = kb.Id, FileName = "kb.txt", FilePath = "kb.txt" };
        await store.CreateDocumentAsync(doc, CancellationToken.None);
        var chunk = new TextChunk
        {
            DocumentId = doc.Id, KnowledgeBaseId = kb.Id,
            Content = "人工智能伦理准则包括公平性、透明性与隐私保护。",
            DocumentName = "kb.txt"
        };
        await store.ReplaceChunksAsync(doc.Id, kb.Id, new[] { chunk }, CancellationToken.None);
        return (store, vectors, kb);
    }

    [Fact]
    public async Task Expander_MqeParsesLines()
    {
        var expander = new QueryExpander(new StubEngine("AI伦理原则\n公平性准则\n隐私保护规范"));
        var result = await expander.ExpandAsync("人工智能伦理", 2);
        Assert.Equal(2, result.Count);
        Assert.Contains("公平性准则", result);
    }

    [Fact]
    public async Task Expander_HydeReturnsParagraph()
    {
        var expander = new QueryExpander(new StubEngine("这是一段关于人工智能伦理的假设性答案文档。"));
        var result = await expander.HypotheticalDocumentAsync("人工智能伦理");
        Assert.Contains("假设性答案", result);
    }

    [Fact]
    public async Task Expander_NoEngine_ReturnsEmpty()
    {
        var expander = new QueryExpander(null);
        Assert.False(expander.IsAvailable);
        Assert.Empty(await expander.ExpandAsync("查询", 2));
        Assert.Null(await expander.HypotheticalDocumentAsync("查询"));
    }

    [Fact]
    public async Task Retrieval_WithMqe_FindsByExpandedQuery()
    {
        using var db = new AppDbContext(":memory:");
        var (store, vectors, kb) = await SeedAsync(db);
        // LLM 把"AI伦理"扩展成含"公平性"的表述，原查询本身无法命中
        var expander = new QueryExpander(new StubEngine("公平性与透明性准则"));
        var service = new RetrievalService(vectors, store, null, 5, expander);

        var result = await service.RetrieveAsync("AI伦理",
            new RetrievalScope
            {
                KnowledgeBaseIds = new[] { kb.Id }, EnableMqe = true, MqeExpansions = 2
            }, CancellationToken.None);

        Assert.NotEmpty(result);
        Assert.Contains("人工智能", result[0].Chunk.Content);
    }

    [Fact]
    public async Task Retrieval_HybridWithoutEmbedding_StillWorks()
    {
        using var db = new AppDbContext(":memory:");
        var (store, vectors, kb) = await SeedAsync(db);
        var expander = new QueryExpander(new StubEngine("人工智能伦理准则"));
        var service = new RetrievalService(vectors, store, null, 5, expander);

        var result = await service.RetrieveAsync("人工智能伦理",
            new RetrievalScope
            {
                KnowledgeBaseIds = new[] { kb.Id }, EnableMqe = true, EnableHyde = true
            }, CancellationToken.None);

        Assert.NotEmpty(result);
        // RRF 融合后同一 chunk 只出现一次
        Assert.Equal(result.Count, result.Select(r => r.Chunk.Id).Distinct().Count());
    }

    [Fact]
    public async Task Retrieval_UnrelatedWithExpansion_StillNoSource()
    {
        using var db = new AppDbContext(":memory:");
        var (store, vectors, kb) = await SeedAsync(db);
        // 扩展出的查询也完全无关，不应产生来源
        var expander = new QueryExpander(new StubEngine("今晚吃什么\n明天去哪里玩"));
        var service = new RetrievalService(vectors, store, null, 5, expander);

        var result = await service.RetrieveAsync("晚饭吃什么",
            new RetrievalScope
            {
                KnowledgeBaseIds = new[] { kb.Id }, EnableMqe = true, MqeExpansions = 2
            }, CancellationToken.None);

        Assert.Empty(result);
    }
}
