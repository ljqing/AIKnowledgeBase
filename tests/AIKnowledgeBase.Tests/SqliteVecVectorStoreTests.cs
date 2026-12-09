namespace AIKnowledgeBase.Tests;

using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Persistence;
using Xunit;

/// <summary>本地向量数据库（sqlite-vec vec0）检索、隔离、迁移与降级行为。</summary>
public class SqliteVecVectorStoreTests
{
    [Fact]
    public void ExtensionLoads_OnCurrentPlatform()
    {
        using var db = new AppDbContext(":memory:");

        Assert.True(db.VectorExtensionAvailable,
            $"sqlite-vec 扩展应随包分发并加载成功：{db.VectorExtensionError}");
        Assert.Contains(SqliteVecLoader.CurrentRid,
            new[] { "win-x64", "linux-x64", "linux-arm64", "osx-x64", "osx-arm64" });
    }

    [Fact]
    public async Task UpsertAndSearch_RanksByCosineSimilarity()
    {
        using var db = new AppDbContext(":memory:");
        var (docStore, chunks, kb) = await SeedAsync(db, "向量库测试");
        var store = new SqliteVecVectorStore(db);

        await store.UpsertAsync(chunks, new[]
        {
            new float[] { 1, 0, 0 },
            new float[] { 0, 1, 0 },
            new float[] { 0.9f, 0.1f, 0 }
        }, CancellationToken.None);

        Assert.True(store.IsNativeIndex);
        Assert.Equal(3, store.Dimensions);

        var hits = await store.SearchAsync(new float[] { 1, 0, 0 }, 3, kb.Id, CancellationToken.None);

        Assert.Equal(3, hits.Count);
        Assert.Equal(chunks[0].Id, hits[0].Chunk.Id);
        Assert.Equal(chunks[2].Id, hits[1].Chunk.Id);
        Assert.Equal(chunks[1].Id, hits[2].Chunk.Id);
        Assert.InRange(hits[0].Score, 0.99, 1.01);
        Assert.True(hits[0].Score > hits[1].Score && hits[1].Score > hits[2].Score);
    }

    [Fact]
    public async Task Search_FiltersByKnowledgeBase()
    {
        using var db = new AppDbContext(":memory:");
        var (_, chunksA, kbA) = await SeedAsync(db, "库A");
        var (_, chunksB, kbB) = await SeedAsync(db, "库B");
        var store = new SqliteVecVectorStore(db);

        await store.UpsertAsync(chunksA.Take(1).ToList(), new[] { new float[] { 1, 0, 0 } }, CancellationToken.None);
        await store.UpsertAsync(chunksB.Take(1).ToList(), new[] { new float[] { 1, 0, 0 } }, CancellationToken.None);

        var hitsA = await store.SearchAsync(new float[] { 1, 0, 0 }, 5, kbA.Id, CancellationToken.None);
        var hitsB = await store.SearchAsync(new float[] { 1, 0, 0 }, 5, kbB.Id, CancellationToken.None);

        Assert.Single(hitsA);
        Assert.Equal(chunksA[0].Id, hitsA[0].Chunk.Id);
        Assert.Single(hitsB);
        Assert.Equal(chunksB[0].Id, hitsB[0].Chunk.Id);
    }

    [Fact]
    public async Task Rebuild_MigratesVectorsFromChunksTable()
    {
        using var db = new AppDbContext(":memory:");
        var (_, chunks, kb) = await SeedAsync(db, "迁移测试");

        // 模拟旧版本：只有 Chunks.Vector，没有 vec0 索引
        var legacy = new SqliteVectorStore(db);
        await legacy.UpsertAsync(chunks.Take(1).ToList(), new[] { new float[] { 0, 0, 1 } }, CancellationToken.None);

        var store = new SqliteVecVectorStore(db);
        var migrated = await store.RebuildAsync(CancellationToken.None);

        Assert.Equal(1, migrated);
        var hits = await store.SearchAsync(new float[] { 0, 0, 1 }, 5, kb.Id, CancellationToken.None);
        Assert.Single(hits);
        Assert.InRange(hits[0].Score, 0.99, 1.01);
    }

    [Fact]
    public async Task DeleteByDocument_RemovesVectorsFromIndex()
    {
        using var db = new AppDbContext(":memory:");
        var (_, chunks, kb) = await SeedAsync(db, "删除测试");
        var store = new SqliteVecVectorStore(db);

        await store.UpsertAsync(chunks.Take(1).ToList(), new[] { new float[] { 1, 0, 0 } }, CancellationToken.None);
        Assert.Single(await store.SearchAsync(new float[] { 1, 0, 0 }, 5, kb.Id, CancellationToken.None));

        await store.DeleteByDocumentAsync(chunks[0].DocumentId, CancellationToken.None);

        Assert.Empty(await store.SearchAsync(new float[] { 1, 0, 0 }, 5, kb.Id, CancellationToken.None));
    }

    [Fact]
    public async Task DimensionChange_RebuildsIndexAutomatically()
    {
        using var db = new AppDbContext(":memory:");
        var (_, chunks, kb) = await SeedAsync(db, "维度测试");
        var store = new SqliteVecVectorStore(db);

        var only = chunks.Take(1).ToList();
        await store.UpsertAsync(only, new[] { new float[] { 1, 0, 0 } }, CancellationToken.None);
        Assert.Equal(3, store.Dimensions);

        await store.UpsertAsync(only, new[] { new float[] { 1, 0, 0, 0 } }, CancellationToken.None);
        Assert.Equal(4, store.Dimensions);

        var hits = await store.SearchAsync(new float[] { 1, 0, 0, 0 }, 5, kb.Id, CancellationToken.None);
        Assert.Single(hits);
        Assert.InRange(hits[0].Score, 0.99, 1.01);
    }

    private static async Task<(SqliteDocumentStore Store, List<TextChunk> Chunks, KnowledgeBase Kb)> SeedAsync(
        AppDbContext db, string name)
    {
        var store = new SqliteDocumentStore(db);
        var kb = new KnowledgeBase { Name = name };
        await store.CreateKnowledgeBaseAsync(kb, CancellationToken.None);

        var doc = new Document { KnowledgeBaseId = kb.Id, FileName = name + ".txt", FilePath = name + ".txt" };
        await store.CreateDocumentAsync(doc, CancellationToken.None);

        var chunks = new List<TextChunk>
        {
            new()
            {
                DocumentId = doc.Id, KnowledgeBaseId = kb.Id,
                Content = name + " 第一段内容", DocumentName = doc.FileName, SourceLocation = "段落 1"
            },
            new()
            {
                DocumentId = doc.Id, KnowledgeBaseId = kb.Id,
                Content = name + " 第二段内容", DocumentName = doc.FileName, SourceLocation = "段落 2"
            },
            new()
            {
                DocumentId = doc.Id, KnowledgeBaseId = kb.Id,
                Content = name + " 第三段内容", DocumentName = doc.FileName, SourceLocation = "段落 3"
            }
        };
        await store.ReplaceChunksAsync(doc.Id, kb.Id, chunks, CancellationToken.None);
        return (store, chunks, kb);
    }
}
