namespace AIKnowledgeBase.Core.Abstractions;

using AIKnowledgeBase.Core.Models;

/// <summary>
/// 多轮 Agent 编排器：按 ReAct / Plan-and-Solve 范式驱动「推理 → 检索 → 观察 → 再推理」循环，
/// 以事件流输出轨迹步骤，最终产出带来源的回答。
/// 引擎作为参数传入，由调用方决定本地 Ollama 或在线 API。
/// </summary>
public interface IAgentOrchestrator
{
    IAsyncEnumerable<AgentEvent> RunAsync(
        AgentRequest request,
        IInferenceEngine engine,
        CancellationToken ct);
}
