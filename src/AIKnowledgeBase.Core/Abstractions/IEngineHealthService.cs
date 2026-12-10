namespace AIKnowledgeBase.Core.Abstractions;

using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Core;

/// <summary>
/// 引擎失败原因：保存"资源键 + 参数"而不是成句文案，切换界面语言后可重新取词，
/// 也不会把操作系统的原始报错（如"连接超时"）混进英文界面。
/// </summary>
public sealed record EngineFailure(string Key, params string?[] Args)
{
    /// <summary>按当前界面语言渲染成一句话。</summary>
    public string Text => Texts.Format(Key, Args.Cast<object?>().ToArray());

    public override string ToString() => Text;
}

/// <summary>
/// 引擎连通性快照。Available 表示"服务可达且配置可用"，不等于"模型一定能推理成功"。
/// </summary>
public sealed record EngineHealthReport(
    bool LocalAvailable,
    bool OnlineAvailable,
    EngineFailure? LocalError,
    EngineFailure? OnlineError);

/// <summary>推理引擎连通性探测。实现放在 Infrastructure（需要 HTTP）。</summary>
public interface IEngineHealthService
{
    /// <summary>并行探测本地 Ollama 与在线 API；任何异常都应被实现内部吞掉并转成不可用结果。</summary>
    Task<EngineHealthReport> CheckAsync(CancellationToken ct);
}

/// <summary>
/// 故障转移策略：把"探测结果 → 该切到哪个引擎 / 当前对话是否可用"做成纯函数，
/// 便于在不启动 UI 的情况下回归验证。
/// </summary>
public static class EngineFailoverPolicy
{
    /// <summary>当前引擎是否可用。</summary>
    public static bool IsUsable(EngineHealthReport report, EngineKind current)
        => current == EngineKind.Local ? report.LocalAvailable : report.OnlineAvailable;

    /// <summary>任一引擎可用即允许对话（具体用哪个由 Decide 决定）。</summary>
    public static bool HasAnyUsable(EngineHealthReport report)
        => report.LocalAvailable || report.OnlineAvailable;

    /// <summary>
    /// 当前引擎不可用且另一侧可用时，返回建议切换到的引擎；否则返回 null。
    /// 两侧都不可用或当前引擎正常时不切换。
    /// </summary>
    public static EngineKind? Decide(EngineHealthReport report, EngineKind current)
    {
        if (IsUsable(report, current)) return null;
        var other = current == EngineKind.Local ? EngineKind.Online : EngineKind.Local;
        return IsUsable(report, other) ? other : null;
    }

    /// <summary>优先引擎：保持当前选择，若不可用则自动挑另一侧可用引擎。</summary>
    public static EngineKind Resolve(EngineHealthReport report, EngineKind preferred)
        => IsUsable(report, preferred) ? preferred : Decide(report, preferred) ?? preferred;
}
