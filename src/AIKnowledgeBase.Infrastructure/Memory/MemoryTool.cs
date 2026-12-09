namespace AIKnowledgeBase.Infrastructure.Memory;

using System.Text;
using System.Text.Json;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;

/// <summary>
/// 记忆工具（教程 MemoryTool 的 C# 版本）：供 Agent 以 add/search/forget/consolidate
/// 四种动作操作记忆，返回人类可读的 Observation 文本。
/// </summary>
public sealed class MemoryTool
{
    private readonly IMemoryManager _manager;
    public MemoryTool(IMemoryManager manager) => _manager = manager;

    /// <summary>从 {"action":"search", ...} 形式的完整 JSON 中分发（Agent 的 memory 动作入口）。</summary>
    public async Task<string> ExecuteCombinedAsync(string json, CancellationToken ct = default)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            var action = doc.RootElement.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String
                ? a.GetString() ?? "" : "search";
            return await ExecuteAsync(action, json, ct);
        }
        catch (Exception ex)
        {
            return $"❌ 记忆操作失败：{ex.Message}";
        }
    }

    public async Task<string> ExecuteAsync(string action, string argumentsJson, CancellationToken ct = default)
    {
        try
        {
            using var args = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            var root = args.RootElement;
            return action.ToLowerInvariant() switch
            {
                "add" => await AddAsync(root, ct),
                "search" => await SearchAsync(root, ct),
                "forget" => await ForgetAsync(root, ct),
                "consolidate" => await ConsolidateAsync(root, ct),
                _ => $"❌ 未知的记忆操作：{action}（支持 add/search/forget/consolidate）"
            };
        }
        catch (Exception ex)
        {
            return $"❌ 记忆操作失败：{ex.Message}";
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

    private async Task<string> AddAsync(JsonElement root, CancellationToken ct)
    {
        var content = GetStr(root, "content");
        if (string.IsNullOrWhiteSpace(content)) return "❌ 添加记忆需要 content 参数";
        var kind = ParseKind(GetStr(root, "memoryType"));
        var id = await _manager.AddAsync(new MemoryItem
        {
            Kind = kind,
            Content = content,
            Importance = Math.Clamp(GetNum(root, "importance", 0.5), 0, 1),
            KnowledgeType = NullIfEmpty(GetStr(root, "knowledgeType"))
        }, ct);
        return $"✅ 记忆已添加（{kind}，ID: {id.ToString()[..8]}...）";
    }

    private async Task<string> SearchAsync(JsonElement root, CancellationToken ct)
    {
        var query = GetStr(root, "query");
        if (string.IsNullOrWhiteSpace(query)) return "❌ 搜索记忆需要 query 参数";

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
            MinImportance = GetNum(root, "minImportance", 0.1)
        }, ct);

        if (hits.Count == 0) return $"🔍 未找到与「{query}」相关的记忆";
        var sb = new StringBuilder();
        sb.AppendLine($"🔍 找到 {hits.Count} 条相关记忆：");
        for (var i = 0; i < hits.Count; i++)
        {
            var h = hits[i];
            var preview = h.Item.Content.Length > 80 ? h.Item.Content[..80] + "..." : h.Item.Content;
            sb.AppendLine($"{i + 1}. [{KindLabel(h.Item.Kind)}] {preview}（重要性：{h.Item.Importance:F2}，分数：{h.Score:F3}）");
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
        return $"🧹 已遗忘 {count} 条记忆（策略：{strategy}）";
    }

    private async Task<string> ConsolidateAsync(JsonElement root, CancellationToken ct)
    {
        var from = ParseKind(GetStr(root, "fromType"));
        var to = ParseKind(GetStr(root, "toType"));
        var count = await _manager.ConsolidateAsync(from, to, GetNum(root, "importanceThreshold", 0.7), ct);
        return $"🔄 已整合 {count} 条记忆（{KindLabel(from)} → {KindLabel(to)}）";
    }

    private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s;
    private static string KindLabel(MemoryKind kind) => kind switch
    {
        MemoryKind.Working => "工作记忆",
        MemoryKind.Episodic => "情景记忆",
        MemoryKind.Semantic => "语义记忆",
        _ => "感知记忆"
    };
}
