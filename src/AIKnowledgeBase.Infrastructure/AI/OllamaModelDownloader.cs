namespace AIKnowledgeBase.Infrastructure.AI;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Core;

/// <summary>
/// 应用内模型下载器实现：委托 Ollama /api/pull，维护进度、取消与状态落库。
/// 取消采用 per-tag CancellationTokenSource 注册表，CancelAsync 按模型名取消。
/// </summary>
public sealed class OllamaModelDownloader : IModelDownloader
{
    private readonly OllamaClient _client;
    private readonly IModelDownloadStore _store;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _active = new(StringComparer.OrdinalIgnoreCase);

    public OllamaModelDownloader(OllamaClient client, IModelDownloadStore store)
    {
        _client = client;
        _store = store;
    }

    public async IAsyncEnumerable<DownloadProgress> DownloadAsync(
        ModelDownloadRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var tag = request.ModelTag;

        // 同一模型重复下载：注册即失败，避免并发重复拉取
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!_active.TryAdd(tag, cts))
        {
            cts.Dispose();
            throw new InvalidOperationException(Texts.Format("ollamamodeldownloader.0211", tag));
        }

        var record = new DownloadedModel
        {
            ModelTag = tag,
            DisplayName = tag,
            Kind = request.Kind,
            SourceUrl = request.SourceUrl ?? "ollama-registry",
            SizeBytes = 0,
            Status = DownloadStatus.Downloading,
            DownloadedAt = DateTimeOffset.Now
        };

        var succeeded = false;
        long lastBytes = 0;

        try
        {
            await _store.UpsertAsync(record, CancellationToken.None);

            await foreach (var progress in _client.PullAsync(tag, cts.Token).WithCancellation(cts.Token))
            {
                lastBytes = progress.BytesDownloaded;

                if (progress.Stage.Equals("success", StringComparison.OrdinalIgnoreCase))
                    succeeded = true;

                record = record with { SizeBytes = lastBytes };
                await _store.UpsertAsync(record, CancellationToken.None);

                yield return progress;
            }
        }
        finally
        {
            // 收敛终态：成功写 Ready + digest，否则写 Failed（取消/异常/中断）
            var finalRecord = succeeded
                ? await BuildReadyRecordAsync(record, tag, lastBytes)
                : record with { Status = DownloadStatus.Failed };

            await _store.UpsertAsync(finalRecord, CancellationToken.None);

            _active.TryRemove(tag, out _);
            cts.Dispose();
        }
    }

    /// <summary>拉取成功后读取 tags 补全 size / digest；读取失败则用最后进度值。</summary>
    private async Task<DownloadedModel> BuildReadyRecordAsync(DownloadedModel record, string tag, long lastBytes)
    {
        long finalSize = lastBytes;
        string? digest = null;
        try
        {
            var installed = await _client.ListInstalledAsync(CancellationToken.None);
            var match = installed.FirstOrDefault(m =>
                string.Equals(m.ModelTag, tag, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                finalSize = match.SizeBytes;
                digest = match.Digest;
            }
        }
        catch
        {
            // 读 tags 失败不影响成功判定
        }

        return record with
        {
            SizeBytes = finalSize,
            Digest = digest,
            Status = DownloadStatus.Ready,
            DownloadedAt = DateTimeOffset.Now
        };
    }

    public Task CancelAsync(string modelTag, CancellationToken ct = default)
    {
        if (_active.TryGetValue(modelTag, out var cts))
            cts.Cancel();
        return Task.CompletedTask;
    }

    public async Task DeleteAsync(string modelTag, CancellationToken ct = default)
    {
        await _client.DeleteAsync(modelTag, ct);
        await _store.DeleteAsync(modelTag, CancellationToken.None);
    }

    public Task<IReadOnlyList<InstalledModel>> ListInstalledAsync(CancellationToken ct = default)
        => _client.ListInstalledAsync(ct);
}
