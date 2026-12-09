namespace AIKnowledgeBase.Tests;

using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Persistence;
using Xunit;

/// <summary>
/// 验证下载状态经真实 SQLite 落库，覆盖 schema 兼容与 upsert 冲突更新。
/// 使用 :memory: 单连接，整个测试期间复用同一 AppDbContext 实例。
/// </summary>
public class ModelDownloadStoreTests
{
    [Fact]
    public async Task Upsert_ShouldInsertThenUpdateSameTag()
    {
        using var db = new AppDbContext(":memory:");
        var store = new SqliteModelDownloadStore(db);
        var tag = "bge-m3:latest";
        var at = DateTimeOffset.Parse("2026-11-21T10:00:00Z");

        var first = new DownloadedModel
        {
            ModelTag = tag,
            DisplayName = "bge-m3",
            Kind = ModelKind.Embedding,
            SourceUrl = "ollama-registry",
            SizeBytes = 100,
            Status = DownloadStatus.Downloading,
            Digest = null,
            DownloadedAt = at
        };
        await store.UpsertAsync(first, CancellationToken.None);

        var readBack = await store.GetAsync(tag, CancellationToken.None);
        Assert.NotNull(readBack);
        Assert.Equal(ModelKind.Embedding, readBack!.Kind);
        Assert.Equal(DownloadStatus.Downloading, readBack.Status);
        Assert.Equal(100, readBack.SizeBytes);
        Assert.Equal(at, readBack.DownloadedAt);

        // 同一 tag 再写一次：应更新而非重复插入
        var updated = first with
        {
            Status = DownloadStatus.Ready,
            SizeBytes = 1234,
            Digest = "sha256:abc",
            DownloadedAt = at.AddMinutes(5)
        };
        await store.UpsertAsync(updated, CancellationToken.None);

        var all = await store.ListAsync(CancellationToken.None);
        Assert.Single(all);
        Assert.Equal(DownloadStatus.Ready, all[0].Status);
        Assert.Equal(1234, all[0].SizeBytes);
        Assert.Equal("sha256:abc", all[0].Digest);
    }

    [Fact]
    public async Task Delete_ShouldRemoveRecord()
    {
        using var db = new AppDbContext(":memory:");
        var store = new SqliteModelDownloadStore(db);
        await store.UpsertAsync(new DownloadedModel
        {
            ModelTag = "qwen2.5:7b",
            DisplayName = "qwen",
            Status = DownloadStatus.Ready
        }, CancellationToken.None);

        Assert.Single(await store.ListAsync(CancellationToken.None));

        await store.DeleteAsync("qwen2.5:7b", CancellationToken.None);

        Assert.Empty(await store.ListAsync(CancellationToken.None));
        Assert.Null(await store.GetAsync("qwen2.5:7b", CancellationToken.None));
    }
}
