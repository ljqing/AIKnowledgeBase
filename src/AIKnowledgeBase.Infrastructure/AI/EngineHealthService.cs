namespace AIKnowledgeBase.Infrastructure.AI;

using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;

/// <summary>
/// 推理引擎连通性探测：并行检查本地 Ollama（GET /api/tags）与在线 Provider（GET {base}/models）。
/// 两个探测互相独立，整体带超时；任何异常都转成"不可用 + 原因"，绝不让检测本身拖垮启动。
/// 构造函数接受 probe 委托，便于在测试里替换成内存桩。
/// </summary>
public sealed class EngineHealthService : IEngineHealthService
{
    /// <summary>探测委托：返回 (是否可用, 失败原因键)，原因统一由资源键表达。</summary>
    public delegate Task<(bool Ok, EngineFailure? Error)> Probe(CancellationToken ct);

    private readonly Probe _localProbe;
    private readonly Probe _onlineProbe;
    private readonly int _timeoutMs;
    private readonly IAppLogger _log;

    /// <summary>生产装配：真实 HTTP 探测。</summary>
    public EngineHealthService(OllamaClient ollama, OnlineApiService onlineApi,
        int timeoutMs = 4000, IAppLogger? logger = null)
        : this(CreateLocalProbe(ollama), CreateOnlineProbe(onlineApi), timeoutMs, logger)
    {
    }

    /// <summary>可测试装配：直接注入两个探测结果。</summary>
    public EngineHealthService(Probe localProbe, Probe onlineProbe,
        int timeoutMs = 4000, IAppLogger? logger = null)
    {
        _localProbe = localProbe;
        _onlineProbe = onlineProbe;
        _timeoutMs = timeoutMs > 0 ? timeoutMs : 4000;
        _log = logger ?? NullAppLogger.Instance;
    }

    public async Task<EngineHealthReport> CheckAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (_timeoutMs > 0) cts.CancelAfter(_timeoutMs);

        var localTask = RunAsync(_localProbe, cts.Token);
        var onlineTask = RunAsync(_onlineProbe, cts.Token);
        await Task.WhenAll(localTask, onlineTask).ConfigureAwait(false);

        var local = localTask.Result;
        var online = onlineTask.Result;
        _log.Info("Engine", Texts.Format("log.engine.checked",
            Texts.Get(local.Ok ? "common.available" : "common.unavailable"),
            Texts.Get(online.Ok ? "common.available" : "common.unavailable")));
        return new EngineHealthReport(local.Ok, online.Ok, local.Error, online.Error);
    }

    private async Task<(bool Ok, EngineFailure? Error)> RunAsync(
        Probe probe, CancellationToken ct)
    {
        try
        {
            return await probe(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return (false, new EngineFailure("engine.timeout"));
        }
        catch (HttpRequestException ex)
        {
            // 原始文本来自 HttpClient/操作系统，语言不随界面切换，只写日志
            _log.Warn("Engine", Texts.Format("log.engine.probeError", ex.Message), ex);
            return (false, new EngineFailure("engine.connectFailed"));
        }
        catch (Exception ex)
        {
            _log.Warn("Engine", Texts.Format("log.engine.probeError", ex.Message), ex);
            return (false, new EngineFailure("engine.probeFailed"));
        }
    }

    // 探测委托只返回原始失败原因，统一由 CheckAsync 的 RunAsync 转成"超时/探测失败"，
    // 避免上层再加一次前缀导致文案重复。
    private static Probe CreateLocalProbe(OllamaClient client) => async ct =>
    {
        await client.ListInstalledAsync(ct).ConfigureAwait(false);
        return (true, null);
    };

    private static Probe CreateOnlineProbe(OnlineApiService api) => async ct =>
    {
        var (config, apiKey) = await api.LoadDefaultAsync(ct).ConfigureAwait(false);
        if (config is null || string.IsNullOrWhiteSpace(config.BaseUrl))
            return (false, new EngineFailure("engine.onlineNotConfigured"));
        if (string.IsNullOrWhiteSpace(config.DefaultModel))
            return (false, new EngineFailure("engine.onlineNoModel"));

        var (ok, key, args) = await api.TestWithReasonAsync(config.BaseUrl, apiKey, ct)
            .ConfigureAwait(false);
        return ok ? (true, null) : (false, new EngineFailure(key, args));
    };

    }
