namespace AIKnowledgeBase.Tests;

using System.Net;
using System.Text;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using Xunit;

public class ModelDownloaderTests
{
    [Fact]
    public async Task ListInstalled_ShouldParseTags()
    {
        const string json = """
            {"models":[
              {"name":"qwen2.5:7b","size":4700000000,"digest":"sha256:abc","modified_at":"2026-11-20T10:00:00Z"},
              {"name":"bge-m3:latest","size":1200000000,"digest":"sha256:def","modified_at":"2026-11-19T08:30:00Z"}
            ]}
            """;
        var client = new OllamaClient(new HttpClient(new StubHandler(_ =>
            Response(HttpStatusCode.OK, json))));

        var models = await client.ListInstalledAsync(CancellationToken.None);

        Assert.Equal(2, models.Count);
        Assert.Equal("qwen2.5:7b", models[0].ModelTag);
        Assert.Equal(4_700_000_000L, models[0].SizeBytes);
        Assert.Equal("sha256:abc", models[0].Digest);
    }

    [Fact]
    public async Task Pull_ShouldStreamProgressAndStopAtSuccess()
    {
        var lines = new[]
        {
            "{\"status\":\"pulling manifest\"}",
            "{\"status\":\"pulling 01ab\",\"completed\":25,\"total\":100}",
            "{\"status\":\"pulling 01ab\",\"completed\":100,\"total\":100}",
            "{\"status\":\"success\"}",
            "{\"status\":\"should-not-be-read\"}" // success 之后不应再读
        };
        var handler = new StubHandler(_ => Response(HttpStatusCode.OK, string.Join("\n", lines)));
        var client = new OllamaClient(new HttpClient(handler));

        var progress = new List<DownloadProgress>();
        await foreach (var p in client.PullAsync("test:7b", CancellationToken.None))
            progress.Add(p);

        Assert.Equal(4, progress.Count);
        Assert.Equal("pulling manifest", progress[0].Stage);
        Assert.Equal(25d, progress[1].Percent);
        Assert.Equal(100d, progress[2].Percent);
        Assert.Equal("success", progress[3].Stage);
    }

    [Fact]
    public async Task Pull_ShouldThrowOnErrorPayload()
    {
        var client = new OllamaClient(new HttpClient(new StubHandler(_ =>
            Response(HttpStatusCode.OK, "{\"error\":\"model not found\"}"))));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.PullAsync("missing:tag", CancellationToken.None))
            {
            }
        });
    }

    [Fact]
    public async Task Download_ShouldPersistReadyOnSuccess()
    {
        var tag = "qwen2.5:7b";
        var tagsJson = $"{{\"models\":[{{\"name\":\"{tag}\",\"size\":4700,\"digest\":\"sha256:ok\"}}]}}";
        var handler = new StubHandler(req =>
            req.Method == HttpMethod.Get
                ? Response(HttpStatusCode.OK, tagsJson)
                : Response(HttpStatusCode.OK,
                    "{\"status\":\"pulling\",\"completed\":100,\"total\":100}\n{\"status\":\"success\"}"));
        var client = new OllamaClient(new HttpClient(handler));
        var store = new InMemoryDownloadStore();
        var downloader = new OllamaModelDownloader(client, store);

        await foreach (var _ in downloader.DownloadAsync(
            new ModelDownloadRequest { ModelTag = tag }, CancellationToken.None))
        {
        }

        var record = await store.GetAsync(tag, CancellationToken.None);
        Assert.NotNull(record);
        Assert.Equal(DownloadStatus.Ready, record!.Status);
        Assert.Equal(4700, record.SizeBytes);
        Assert.Equal("sha256:ok", record.Digest);
    }

    [Fact]
    public async Task Download_ShouldMarkFailedOnCancellation()
    {
        var tag = "slow:model";
        var handler = new StubHandler(async (req, ct) =>
        {
            // 持续输出直到取消
            var sb = new StringBuilder();
            for (var i = 0; i < 100; i++)
                sb.Append("{\"status\":\"pulling\",\"completed\":1,\"total\":100}\n");
            await Task.Delay(Timeout.Infinite, ct);
            return Response(HttpStatusCode.OK, sb.ToString());
        });
        var client = new OllamaClient(new HttpClient(handler));
        var store = new InMemoryDownloadStore();
        var downloader = new OllamaModelDownloader(client, store);

        using var cts = new CancellationTokenSource();
        var enumeration = Task.Run(async () =>
        {
            await foreach (var _ in downloader.DownloadAsync(
                new ModelDownloadRequest { ModelTag = tag }, cts.Token))
            {
            }
        });

        // 等待下载进入 active 注册表后取消
        await Task.Delay(150);
        await downloader.CancelAsync(tag);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => enumeration);

        var record = await store.GetAsync(tag, CancellationToken.None);
        Assert.NotNull(record);
        Assert.Equal(DownloadStatus.Failed, record!.Status);
    }

    [Fact]
    public async Task Download_ShouldRejectDuplicate()
    {
        var tag = "dup:model";
        var handler = new StubHandler(async (req, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Response(HttpStatusCode.OK, "");
        });
        var downloader = new OllamaModelDownloader(
            new OllamaClient(new HttpClient(handler)), new InMemoryDownloadStore());

        using var cts = new CancellationTokenSource();
        var first = Task.Run(async () =>
        {
            await foreach (var _ in downloader.DownloadAsync(
                new ModelDownloadRequest { ModelTag = tag }, cts.Token))
            {
            }
        });
        await Task.Delay(150);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in downloader.DownloadAsync(
                new ModelDownloadRequest { ModelTag = tag }, CancellationToken.None))
            {
            }
        });

        cts.Cancel();
        try { await first; } catch (OperationCanceledException) { }
    }

    private static HttpResponseMessage Response(HttpStatusCode code, string content) => new(code)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/json")
    };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
            : this((req, _) => Task.FromResult(handler(req)))
        {
        }

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
            => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => _handler(request, ct);
    }

    private sealed class InMemoryDownloadStore : IModelDownloadStore
    {
        private readonly Dictionary<string, DownloadedModel> _items = new(StringComparer.OrdinalIgnoreCase);

        public Task UpsertAsync(DownloadedModel model, CancellationToken ct)
        {
            _items[model.ModelTag] = model;
            return Task.CompletedTask;
        }

        public Task<DownloadedModel?> GetAsync(string modelTag, CancellationToken ct)
            => Task.FromResult(_items.TryGetValue(modelTag, out var m) ? m : null);

        public Task<IReadOnlyList<DownloadedModel>> ListAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<DownloadedModel>>(_items.Values.ToList());

        public Task DeleteAsync(string modelTag, CancellationToken ct)
        {
            _items.Remove(modelTag);
            return Task.CompletedTask;
        }
    }
}
