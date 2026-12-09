namespace AIKnowledgeBase.Infrastructure.OCR;

using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core;

/// <summary>禁用 OCR 时的空实现：始终不可用，识别返回空串，保证上层无需判空。</summary>
public sealed class NoOpOcrService : IOcrService
{
    public bool IsAvailable => false;
    public string EngineName => Texts.Get("noopocr.0258");
    public Task<string> RecognizeAsync(byte[] imageBytes, CancellationToken ct)
        => Task.FromResult(string.Empty);
}
