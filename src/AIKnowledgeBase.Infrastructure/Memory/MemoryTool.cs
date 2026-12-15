namespace AIKnowledgeBase.Infrastructure.Memory;

using System.Text;
using System.Text.Json;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Core;

/// <summary>
/// 记忆工具（教程 MemoryTool 的 C# 版本）：供 Agent 以 add/search/forget/consolidate
/// 四种动作操作记忆，返回人类可读的 Observation 文本。
/// </summary>
public sealed class MemoryTool : IAgentTool
{
    private readonly IMemoryManager _manager;
    public MemoryTool(IMemoryManager manager) => _manager = manager;

    public string Name => "memory";

    public string PromptLine(bool direct) =>
        Texts.Get("memory.0240") +
        Texts.Get("memory.0241");

    public ToolDefinition GetDefinition(bool direct) => new()
    {
        Name = Name,
        Description = Texts.Get("tooldesc.memory"),
        ParametersJson = """
            {
              "type":"object",
              "properties":{
                "action":{"type":"string","enum":["search","add","forget","consolidate"],"description":"Operation to perform"},
                "query":{"type":"string","description":"Query for action=search"},
                "content":{"type":"string","description":"Memory content for action=add"},
                "memoryType":{"type":"string","enum":["working","episodic","semantic","perceptual"]},
                "memoryTypes":{"type":"array","items":{"type":"string"}},
                "limit":{"type":"integer"},
                "importance":{"type":"number"},
                "minImportance":{"type":"number"},
                "knowledgeType":{"type":"string"},
                "strategy":{"type":"string","enum":["importance_based","time_based","capacity_based"]},
                "threshold":{"type":"number"},
                "maxAgeDays":{"type":"integer"},
                "fromType":{"type":"string"},
                "toType":{"type":"string"},
                "importanceThreshold":{"type":"number"}
              },
              "required":["action"]
            }
            """
    };

    public string NormalizeArguments(string argumentsJson)
        => string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson.Trim();

    public bool IsEnabled(AgentRequest request) => request.UseMemory;

    public string StatusText(string input) => Texts.Get("memory.0242");

    async Task<ToolExecutionResult> IAgentTool.ExecuteAsync(
        string input, AgentRequest request, CancellationToken ct)
        => new() { Observation = await ExecuteCombinedAsync(input, ct, request.SessionId) };

    /// <summary>
    /// 从 {"action":"search", ...} 形式的完整 JSON 中分发（Agent 的 memory 动作入口）。
    /// sessionId 为当前会话：工作记忆按会话隔离，语义/情景记忆跨会话共享。
    /// </summary>
    public async Task<string> ExecuteCombinedAsync(string json, CancellationToken ct = default,
        Guid? sessionId = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            var action = doc.RootElement.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String
                ? a.GetString() ?? "" : "search";
            return await ExecuteAsync(action, json, ct, sessionId);
        }
        catch (Exception ex)
        {
            return Texts.Format("memory.0243", ex.Message);
        }
    }

    public async Task<string> ExecuteAsync(string action, string argumentsJson,
        CancellationToken ct = default, Guid? sessionId = null)
    {
        try
        {
            using var args = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            var root = args.RootElement;
            return action.ToLowerInvariant() switch
            {
                "add" => await AddAsync(root, sessionId, ct),
                "search" => await SearchAsync(root, sessionId, ct),
                "forget" => await ForgetAsync(root, ct),
                "consolidate" => await ConsolidateAsync(root, ct),
                _ => Texts.Format("memory.0244", action)
            };
        }
        catch (Exception ex)
        {
            return Texts.Format("memory.0245", ex.Message);
        }
    }

    private static string GetStr(JsonElement root, string name)
        => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static double GetNum(JsonElement root, string name, double fallback)
        => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;

    private static int GetInt(JsonElement root, string name, int fallback)
        => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : fallback;

    private static MemoryKind ParseKind(string s) => s.ToLowerInvariant() switch
    {
        "working" or "工作" => MemoryKind.Working,
        "episodic" or "情景" => MemoryKind.Episodic,
        "semantic" or "语义" => MemoryKind.Semantic,
        "perceptual" or "感知" => MemoryKind.Perceptual,
        _ => MemoryKind.Episodic
    };

    private async Task<string> AddAsync(JsonElement root, Guid? sessionId, CancellationToken ct)
    {
        var content = GetStr(root, "content");
        if (string.IsNullOrWhiteSpace(content)) return Texts.Get("memory.0246");
        var kind = ParseKind(GetStr(root, "memoryType"));
        var id = await _manager.AddAsync(new MemoryItem
        {
            Kind = kind,
            Content = content,
            Importance = Math.Clamp(GetNum(root, "importance", 0.5), 0, 1),
            KnowledgeType = NullIfEmpty(GetStr(root, "knowledgeType")),
            SessionId = sessionId
        }, ct);
        return Texts.Format("memory.0247", kind, id.ToString()[..8]);
    }

    private async Task<string> SearchAsync(JsonElement root, Guid? sessionId, CancellationToken ct)
    {
        var query = GetStr(root, "query");
        if (string.IsNullOrWhiteSpace(query)) return Texts.Get("memory.0248");

        IReadOnlyList<MemoryKind>? kinds = null;
        if (root.TryGetProperty("memoryType", out var single) && single.ValueKind == JsonValueKind.String)
            kinds = new[] { ParseKind(single.GetString() ?? "") };
        else if (root.TryGetProperty("memoryTypes", out var many) && many.ValueKind == JsonValueKind.Array)
            kinds = many.EnumerateArray().Select(x => ParseKind(x.GetString() ?? "")).ToList();

        var hits = await _manager.RetrieveAsync(new MemoryQuery
        {
            Query = query,
            Limit = GetInt(root, "limit", 5),
            Kinds = kinds,
            SessionId = sessionId,
            MinImportance = GetNum(root, "minImportance", 0.1)
        }, ct);

        if (hits.Count == 0) return Texts.Format("memory.0249", query);
        var sb = new StringBuilder();
        sb.AppendLine(Texts.Format("memory.0250", hits.Count));
        for (var i = 0; i < hits.Count; i++)
        {
            var h = hits[i];
            var preview = h.Item.Content.Length > 80 ? h.Item.Content[..80] + "..." : h.Item.Content;
            sb.AppendLine(Texts.Format("memory.0251", i + 1, KindLabel(h.Item.Kind), preview, h.Item.Importance, h.Score));
        }
        return sb.ToString().TrimEnd();
    }

    private async Task<string> ForgetAsync(JsonElement root, CancellationToken ct)
    {
        var strategyText = GetStr(root, "strategy");
        var strategy = strategyText.ToLowerInvariant() switch
        {
            "time_based" or "time" or "时间" => ForgetStrategy.TimeBased,
            "capacity_based" or "capacity" or "容量" => ForgetStrategy.CapacityBased,
            _ => ForgetStrategy.ImportanceBased
        };
        var count = await _manager.ForgetAsync(strategy,
            threshold: GetNum(root, "threshold", 0.1),
            maxAgeDays: GetInt(root, "maxAgeDays", 30), ct: ct);
        return Texts.Format("memory.0252", count, strategy);
    }

    private async Task<string> ConsolidateAsync(JsonElement root, CancellationToken ct)
    {
        var from = ParseKind(GetStr(root, "fromType"));
        var to = ParseKind(GetStr(root, "toType"));
        var count = await _manager.ConsolidateAsync(from, to, GetNum(root, "importanceThreshold", 0.7), ct);
        return Texts.Format("memory.0253", count, KindLabel(from), KindLabel(to));
    }

    private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s;

    /// <summary>记忆类型的中文标签（对话提示词与工具输出共用）。</summary>
    public static string KindLabel(MemoryKind kind) => kind switch
    {
        MemoryKind.Working => Texts.Get("memory.0254"),
        MemoryKind.Episodic => Texts.Get("memory.0255"),
        MemoryKind.Semantic => Texts.Get("memory.0256"),
        _ => Texts.Get("memory.0257")
    };
}
