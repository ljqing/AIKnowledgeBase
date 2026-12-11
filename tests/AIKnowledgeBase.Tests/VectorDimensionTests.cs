namespace AIKnowledgeBase.Tests;

using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Memory;
using AIKnowledgeBase.Infrastructure.Parsing;
using AIKnowledgeBase.Infrastructure.Persistence;
using Xunit;

/// <summary>
/// 向量维度一致性：换嵌入模型后，旧维度的向量不能参与相似度计算，
/// 回填要能识别并重建，否则搜索会拿两个不同空间的向量硬算余弦。
/// </summary>
public class VectorDimensionTests
{
    [Fact]
    public async Task VectorSearch_SkipsVectorsOfOtherDimension()
    {
        using var db = new AppDbContext(":memory:");
        var store = new SqliteDocumentStore(db);
        var vectors = new SqliteVectorStore(db);

        var kb = new KnowledgeBase { Name = "维度库" };
        await store.CreateKnowledgeBaseAsync(kb, CancellationToken.None);

        // 先用 4 维模型索引一篇，再用 8 维模型索引另一篇，模拟中途换模型
        await IndexAsync(db, store, vectors, kb.Id, new FixedEmbedding(4), "四维文档.txt", "四维模型的旧内容");
        await IndexAsync(db, store, vectors, kb.Id, new FixedEmbedding(8), "八维文档.txt", "八维模型的新内容");

        var oldHits = await vectors.SearchAsync(new FixedEmbedding(4).Vector, 5, kb.Id, CancellationToken.None);
        Assert.All(oldHits, hit => Assert.Equal("四维文档.txt", hit.Chunk.DocumentName));

        var newHits = await vectors.SearchAsync(new FixedEmbedding(8).Vector, 5, kb.Id, CancellationToken.None);
        Assert.All(newHits, hit => Assert.Equal("八维文档.txt", hit.Chunk.DocumentName));
    }

    [Fact]
    public async Task Backfill_ReembedsVectorsWithStaleDimension()
    {
        using var db = new AppDbContext(":memory:");
        var store = new SqliteDocumentStore(db);
        var vectors = new SqliteVectorStore(db);

        var kb = new KnowledgeBase { Name = "重建库" };
        await store.CreateKnowledgeBaseAsync(kb, CancellationToken.None);
        await IndexAsync(db, store, vectors, kb.Id, new FixedEmbedding(4), "旧模型.txt", "旧模型写入的内容");

        var staleBefore = await store.CountChunksWithStaleVectorAsync(8, CancellationToken.None);
        Assert.True(staleBefore > 0);
        Assert.NotEmpty(await store.ListChunksNeedingVectorAsync(8, 100, CancellationToken.None));

        var backfill = new VectorBackfillService(
            store, vectors, new FixedEmbedding(8), new SqliteMemoryStore(db));
        await backfill.RunAsync(CancellationToken.None);

        // 所有分块都变成 8 维，旧维度不再残留
        Assert.Equal(0, await store.CountChunksWithStaleVectorAsync(8, CancellationToken.None));
        Assert.Empty(await store.ListChunksNeedingVectorAsync(8, 100, CancellationToken.None));
    }

    private static async Task IndexAsync(
        AppDbContext db, SqliteDocumentStore store, SqliteVectorStore vectors,
        Guid kbId, IEmbeddingProvider embedding, string fileName, string content)
    {
        var indexing = new IndexingService(
            new CompositeDocumentParser(), new TextChunker(), store, vectors,
            embedding, new ChunkOptions { MaxTokens = 512, OverlapTokens = 50 });

        var dir = Path.Combine(Path.GetTempPath(), $"kb-dim-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, fileName);
        await File.WriteAllTextAsync(path, content, CancellationToken.None);
        try
        {
            var doc = await indexing.IndexAsync(path, kbId, null, CancellationToken.None);
            Assert.Equal(DocumentStatus.Indexed, doc.Status);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>固定维度替身：每个向量是同一个方向，方便断言"命中/不命中"。</summary>
    private sealed class FixedEmbedding : IEmbeddingProvider
    {
        private readonly float[] _vector;

        public FixedEmbedding(int dimensions)
        {
            _vector = new float[dimensions];
            _vector[0] = 1f;
            _vector[dimensions - 1] = 0.5f;
        }

        public EmbeddingKind Kind => EmbeddingKind.Onnx;

        public int Dimensions => _vector.Length;

        public float[] Vector => (float[])_vector.Clone();

        public Task<float[][]> EmbedAsync(IEnumerable<string> texts, CancellationToken ct)
            => Task.FromResult(texts.Select(_ => (float[])_vector.Clone()).ToArray());
    }
}