namespace AIKnowledgeBase.Tests;

using System.Net;
using System.Security.Cryptography;
using System.Text;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using Xunit;

public class ResumableDownloaderTests
{
    [Fact]
    public async Task Download_ShouldResumeFromPartAndVerify()
    {
        var content = Encoding.UTF8.GetBytes("hello resumable world");
        var sha = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        var tmp = Path.Combine(Path.GetTempPath(), "aikb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);

        try
        {
            var tag = "test:gguf";
            var partPath = Path.Combine(tmp, "test_gguf.gguf.part");
            // 预置前 6 字节模拟中断残留
            await File.WriteAllBytesAsync(partPath, content[..6]);

            long? observedRangeFrom = null;
            var handler = new StubHandler(req =>
            {
                if (req.Method == HttpMethod.Head)
                {
                    var head = new HttpResponseMessage(HttpStatusCode.OK);
                    head.Content = new ByteArrayContent(Array.Empty<byte>());
                    head.Content.Headers.ContentLength = content.Length;
                    head.Headers.AcceptRanges.Add("bytes");
                    return head;
                }
                if (req.Headers.Range is not null)
                    observedRangeFrom = req.Headers.Range.Ranges.First().From;

                var remaining = content[6..];
                var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(remaining)
                };
                resp.Content.Headers.ContentLength = remaining.Length;
                return resp;
            });

            var store = new InMemoryDownloadStore();
            var downloader = BuildDownloader(handler, store, tmp);

            await foreach (var _ in downloader.DownloadAsync(
                new ModelDownloadRequest { ModelTag = tag, SourceUrl = "https://example.com/m.gguf", ExpectedSha256 = sha },
                CancellationToken.None))
            {
            }

            Assert.Equal(6L, observedRangeFrom);
            Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(tmp, "test_gguf.gguf")));
            Assert.False(File.Exists(partPath));

            var record = await store.GetAsync(tag, CancellationToken.None);
            Assert.NotNull(record);
            Assert.Equal(DownloadStatus.Ready, record!.Status);
            Assert.Equal(sha, record.Digest);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public async Task Download_ShouldCleanupPartOnHashMismatch()
    {
        var content = Encoding.UTF8.GetBytes("corrupted");
        var tmp = Path.Combine(Path.GetTempPath(), "aikb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);

        try
        {
            var handler = new StubHandler(req =>
            {
                if (req.Method == HttpMethod.Head)
                {
                    var head = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Array.Empty<byte>()) };
                    head.Content.Headers.ContentLength = content.Length;
                    head.Headers.AcceptRanges.Add("bytes");
                    return head;
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
            });
            var store = new InMemoryDownloadStore();
            var downloader = BuildDownloader(handler, store, tmp);

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await foreach (var _ in downloader.DownloadAsync(
                    new ModelDownloadRequest
                    {
                        ModelTag = "bad:sha",
                        SourceUrl = "https://example.com/m.gguf",
                        ExpectedSha256 = new string('0', 64)
                    }, CancellationToken.None))
                {
                }
            });

            var partPath = Path.Combine(tmp, "bad_sha.gguf.part");
            Assert.False(File.Exists(partPath));
            Assert.Equal(DownloadStatus.Failed, (await store.GetAsync("bad:sha", CancellationToken.None))!.Status);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    private static ResumableModelDownloader BuildDownloader(
        HttpMessageHandler handler, InMemoryDownloadStore store, string modelsDirectory)
    {
        var http = new HttpClient(handler);
        var ollama = new OllamaClient(http);
        var rangeClient = new RangeDownloadClient(new HttpClient(handler));
        var fallback = new OllamaModelDownloader(ollama, store);
        return new ResumableModelDownloader(rangeClient, ollama, fallback, store, modelsDirectory);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(_handler(request));
    }

    private sealed class InMemoryDownloadStore : IModelDownloadStore
    {
        private readonly Dictionary<string, DownloadedModel> _items = new(StringComparer.OrdinalIgnoreCase);
        public Task UpsertAsync(DownloadedModel model, CancellationToken ct) { _items[model.ModelTag] = model; return Task.CompletedTask; }
        public Task<DownloadedModel?> GetAsync(string modelTag, CancellationToken ct)
            => Task.FromResult(_items.TryGetValue(modelTag, out var m) ? m : null);
        public Task<IReadOnlyList<DownloadedModel>> ListAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<DownloadedModel>>(_items.Values.ToList());
        public Task DeleteAsync(string modelTag, CancellationToken ct) { _items.Remove(modelTag); return Task.CompletedTask; }
    }
}
