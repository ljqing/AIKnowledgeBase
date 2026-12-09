namespace AIKnowledgeBase.Infrastructure.AI;

using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using AIKnowledgeBase.Core.Models;

/// <summary>
/// 应用侧字节流下载：HTTP Range 断点续传，直接写入 .part 临时文件。
/// HttpClient 由外部注入，便于用 stub handler 模拟 Range 响应。
/// </summary>
public sealed class RangeDownloadClient
{
    private readonly HttpClient _http;

    public RangeDownloadClient(HttpClient http) => _http = http;

    public sealed record Metadata(long ContentLength, string? ETag, bool AcceptRanges);

    /// <summary>HEAD 探测文件元数据；HEAD 不可用时降级为"不支持 Range"。</summary>
    public async Task<Metadata> GetMetadataAsync(string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            using var resp = await _http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            var length = resp.Content.Headers.ContentLength ?? 0;
            var etag = resp.Headers.ETag?.Tag;
            var accept = resp.Headers.AcceptRanges.Contains("bytes");
            return new Metadata(length, etag, accept);
        }
        catch
        {
            return new Metadata(0, null, false);
        }
    }

    /// <summary>
    /// 从 offset 处续传，追加写入 partPath。服务器忽略 Range（返回 200）时自动从头重写。
    /// </summary>
    public async IAsyncEnumerable<DownloadProgress> DownloadAsync(
        string url,
        string partPath,
        long offset,
        string modelTag,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (offset > 0)
            req.Headers.Range = new RangeHeaderValue(offset, null);

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        var isPartial = resp.StatusCode == HttpStatusCode.PartialContent;
        var effectiveOffset = isPartial ? offset : 0;
        var remaining = resp.Content.Headers.ContentLength;
        var total = effectiveOffset + (remaining ?? 0);

        var dir = Path.GetDirectoryName(partPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = new FileStream(
            partPath,
            effectiveOffset > 0 ? FileMode.Append : FileMode.Create,
            FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true);

        var buffer = new byte[81920];
        var downloaded = effectiveOffset;
        while (true)
        {
            var n = await src.ReadAsync(buffer, ct);
            if (n == 0)
                break;
            await dst.WriteAsync(buffer.AsMemory(0, n), ct);
            downloaded += n;

            yield return new DownloadProgress
            {
                ModelTag = modelTag,
                Stage = "downloading",
                BytesDownloaded = downloaded,
                TotalBytes = total,
                Percent = total > 0 ? Math.Min(100d, downloaded * 100d / total) : 0d
            };
        }
    }
}
