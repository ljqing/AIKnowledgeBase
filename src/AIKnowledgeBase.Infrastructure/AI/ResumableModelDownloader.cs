namespace AIKnowledgeBase.Infrastructure.AI;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Core;

/// <summary>
/// 应用侧自主管理的模型下载器：
/// - SourceUrl 为空 → 委托 OllamaModelDownloader 走 /api/pull（兼容仓库拉取）
/// - SourceUrl 非空 → 应用自己走 HTTP Range 断点续传，写 .part、校验、注册到 Ollama
/// 取消时保留 .part 供下次续传；校验失败清理残片。
/// </summary>
public sealed class ResumableModelDownloader : IModelDownloader
{
    private readonly RangeDownloadClient _range;
    private readonly OllamaClient _ollama;
    private readonly OllamaModelDownloader _fallback;
    private readonly IModelDownloadStore _store;
    private readonly string _modelsDirectory;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _active = new(StringComparer.OrdinalIgnoreCase);

    public ResumableModelDownloader(
        RangeDownloadClient range,
        OllamaClient ollama,
        OllamaModelDownloader fallback,
        IModelDownloadStore store,
        string modelsDirectory)
    {
        _range = range;
        _ollama = ollama;
        _fallback = fallback;
        _store = store;
        _modelsDirectory = modelsDirectory;
    }

    public async IAsyncEnumerable<DownloadProgress> DownloadAsync(
        ModelDownloadRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        // 无直连源：保持原有 Ollama pull 路径
        if (string.IsNullOrWhiteSpace(request.SourceUrl))
        {
            await foreach (var p in _fallback.DownloadAsync(request, ct).WithCancellation(ct))
                yield return p;
            yield break;
        }

        var tag = request.ModelTag;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!_active.TryAdd(tag, cts))
        {
            cts.Dispose();
            throw new InvalidOperationException(Texts.Format("resumablemodeldownloader.0231", tag));
        }

        var targetPath = Path.Combine(_modelsDirectory, Sanitize(tag) + ".gguf");
        var partPath = targetPath + ".part";
        var record = new DownloadedModel
        {
            ModelTag = tag,
            DisplayName = tag,
            Kind = request.Kind,
            SourceUrl = request.SourceUrl,
            SizeBytes = 0,
            LocalPath = targetPath,
            Status = DownloadStatus.Downloading,
            DownloadedAt = DateTimeOffset.Now
        };

        var succeeded = false;
        long lastBytes = 0;
        string? fileSha = null;

        try
        {
            Directory.CreateDirectory(_modelsDirectory);
            var meta = await _range.GetMetadataAsync(request.SourceUrl, cts.Token);
            EnsureFreeSpace(_modelsDirectory, meta.ContentLength);

            // 断点续传：part 已存在则从末尾续写；part 反超总量则丢弃重下
            long offset = 0;
            if (File.Exists(partPath))
            {
                offset = new FileInfo(partPath).Length;
                if (meta.ContentLength > 0 && offset >= meta.ContentLength)
                {
                    File.Delete(partPath);
                    offset = 0;
                }
            }

            record = record with { SizeBytes = offset };
            await _store.UpsertAsync(record, CancellationToken.None);

            await foreach (var p in _range.DownloadAsync(request.SourceUrl, partPath, offset, tag, cts.Token)
                               .WithCancellation(cts.Token))
            {
                lastBytes = p.BytesDownloaded;
                yield return p;
            }

            // 完整性校验
            fileSha = await ComputeSha256Async(partPath, cts.Token);
            if (!string.IsNullOrWhiteSpace(request.ExpectedSha256) &&
                !fileSha.Equals(request.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(partPath);
                throw new InvalidOperationException(
                    Texts.Format("resumablemodeldownloader.0232", tag, request.ExpectedSha256, fileSha));
            }

            // 校验通过：part 转正
            File.Move(partPath, targetPath, overwrite: true);

            // 注册到推理引擎（失败不回滚文件，文件本身完整，可重试注册）
            await _ollama.CreateFromGgufAsync(tag, targetPath, CancellationToken.None);

            succeeded = true;
            yield return new DownloadProgress
            {
                ModelTag = tag,
                Stage = "success",
                BytesDownloaded = lastBytes,
                TotalBytes = lastBytes,
                Percent = 100d
            };
        }
        finally
        {
            DownloadedModel finalRecord;
            if (succeeded)
            {
                finalRecord = record with
                {
                    Status = DownloadStatus.Ready,
                    SizeBytes = lastBytes,
                    Digest = fileSha,
                    DownloadedAt = DateTimeOffset.Now
                };
            }
            else
            {
                // 取消 → Paused 保留残片供续传；异常/校验失败 → Failed
                var status = cts.IsCancellationRequested ? DownloadStatus.Paused : DownloadStatus.Failed;
                var partSize = File.Exists(partPath) ? new FileInfo(partPath).Length : lastBytes;
                finalRecord = record with { Status = status, SizeBytes = partSize };
            }

            await _store.UpsertAsync(finalRecord, CancellationToken.None);
            _active.TryRemove(tag, out _);
            cts.Dispose();
        }
    }

    public Task CancelAsync(string modelTag, CancellationToken ct = default)
    {
        // 保留 .part —— 这是断点续传的关键
        if (_active.TryGetValue(modelTag, out var cts))
            cts.Cancel();
        return Task.CompletedTask;
    }

    public async Task DeleteAsync(string modelTag, CancellationToken ct = default)
    {
        await _ollama.DeleteAsync(modelTag, ct);
        await _store.DeleteAsync(modelTag, CancellationToken.None);

        var targetPath = Path.Combine(_modelsDirectory, Sanitize(modelTag) + ".gguf");
        foreach (var path in new[] { targetPath, targetPath + ".part" })
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException) { /* 文件占用等，忽略 */ }
        }
    }

    public Task<IReadOnlyList<InstalledModel>> ListInstalledAsync(CancellationToken ct = default)
        => _ollama.ListInstalledAsync(ct);

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void EnsureFreeSpace(string directory, long required)
    {
        if (required <= 0) return;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (string.IsNullOrEmpty(root)) return;
            var drive = new DriveInfo(root);
            if (drive.AvailableFreeSpace < required)
                throw new IOException(Texts.Format("resumablemodeldownloader.0233", required, drive.AvailableFreeSpace));
        }
        catch (DriveNotFoundException) { /* 无法判断的卷类型跳过检查 */ }
    }

    private static string Sanitize(string tag)
        => string.Concat(tag.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
}
