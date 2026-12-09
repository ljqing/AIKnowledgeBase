namespace AIKnowledgeBase.Infrastructure.OCR;

using AIKnowledgeBase.Core.Abstractions;

/// <summary>禁用 OCR 时的空实现：始终不可用，识别返回空串，保证上层无需判空。</summary>
public sealed class NoOpOcrService : IOcrService
{
    public bool IsAvailable => false;
    public string EngineName => "OCR 已禁用";
    public Task<string> RecognizeAsync(byte[] imageBytes, CancellationToken ct)
        => Task.FromResult(string.Empty);
}
