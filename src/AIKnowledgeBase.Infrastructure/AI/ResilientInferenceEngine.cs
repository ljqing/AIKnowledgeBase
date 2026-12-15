namespace AIKnowledgeBase.Infrastructure.AI;

using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;

/// <summary>
/// 带自动降级的推理引擎包装器：主引擎在"尚未产出任何 token"时连接失败或空响应，
/// 自动改用备用引擎重跑同一请求；已流式输出的中途失败不重发，避免答案前后重复。
/// 取消（用户点停止）不触发降级。
/// </summary>
public sealed class ResilientInferenceEngine : IInferenceEngine
{
    private readonly IInferenceEngine _primary;
    private readonly IInferenceEngine? _fallback;
    private readonly Action<EngineKind, string>? _onFallback;
    private readonly IAppLogger _log;

    public ResilientInferenceEngine(
        IInferenceEngine primary,
        IInferenceEngine? fallback = null,
        Action<EngineKind, string>? onFallback = null,
        IAppLogger? logger = null)
    {
        _primary = primary;
        _fallback = fallback;
        _onFallback = onFallback;
        _log = logger ?? NullAppLogger.Instance;
    }

    public EngineKind Kind => _primary.Kind;

    /// <summary>本次生成是否发生了引擎降级。</summary>
    public bool DidFallBack { get; private set; }

    /// <summary>降级到的引擎；未降级时为 null。</summary>
    public EngineKind? FallbackKind { get; private set; }

    /// <summary>触发降级的原始错误。</summary>
    public string? FallbackReason { get; private set; }

    public async IAsyncEnumerable<string> GenerateAsync(
        ChatRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var ev in GenerateEventsAsync(request, ct).ConfigureAwait(false))
        {
            if (ev is InferenceTextDelta delta)
                yield return delta.Text;
        }
    }

    public async IAsyncEnumerable<InferenceEvent> GenerateEventsAsync(
        ChatRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var yielded = false;
        Exception? primaryError = null;

        // try 只带 finally（C# 允许在其中 yield return），内层 try/catch 只包住 MoveNextAsync。
        var enumerator = _primary.GenerateEventsAsync(request, ct).GetAsyncEnumerator(ct);
        try
        {
            while (true)
            {
                bool hasNext;
                try
                {
                    hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (!yielded && _fallback is not null && !ct.IsCancellationRequested)
                {
                    primaryError = ex;
                    break;
                }

                if (!hasNext) break;
                yielded = true;
                yield return enumerator.Current;
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }

        // 主引擎正常产出过事件：直接结束（中途异常已向上冒泡，不重发避免重复输出）
        if (primaryError is null && yielded) yield break;

        // 无备用引擎：把原始异常原样抛出，由编排器转成用户可见的错误提示
        if (_fallback is null)
        {
            if (primaryError is not null) ExceptionDispatchInfo.Capture(primaryError).Throw();
            yield break;
        }

        var reason = primaryError?.Message ?? Texts.Get("engine.emptyResponse");
        DidFallBack = true;
        FallbackKind = _fallback.Kind;
        FallbackReason = reason;
        _log.Warn("Inference", Texts.Format("log.engine.fallback",
            EngineName(_primary.Kind), EngineName(_fallback.Kind)), primaryError);
        _onFallback?.Invoke(_fallback.Kind, reason);

        var fb = _fallback.GenerateEventsAsync(request, ct).GetAsyncEnumerator(ct);
        try
        {
            while (await fb.MoveNextAsync().ConfigureAwait(false))
                yield return fb.Current;
        }
        finally
        {
            await fb.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static string EngineName(EngineKind kind)
        => Texts.Get(kind == EngineKind.Local ? "engine.local" : "engine.online");
}
