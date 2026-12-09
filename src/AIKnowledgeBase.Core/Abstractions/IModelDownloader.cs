namespace AIKnowledgeBase.Core.Abstractions;

using AIKnowledgeBase.Core.Models;

/// <summary>
/// 应用内模型下载器。当前实现委托 Ollama /api/pull 并解析流式进度，
/// 通过接口预留替换为直连 GGUF 仓库的实现。
/// </summary>
public interface IModelDownloader
{
    IAsyncEnumerable<DownloadProgress> DownloadAsync(ModelDownloadRequest request, CancellationToken ct);

    Task CancelAsync(string modelTag, CancellationToken ct);

    Task DeleteAsync(string modelTag, CancellationToken ct);

    Task<IReadOnlyList<InstalledModel>> ListInstalledAsync(CancellationToken ct);
}
