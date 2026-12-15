namespace AIKnowledgeBase.Infrastructure.Tools;

using System.Globalization;
using System.Text.Json;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Core;

/// <summary>
/// 时间工具：供 Agent 通过 Action: time() 调用，返回当前本地时间、UTC 时间或指定时区时间。
/// 纯本地计算、无外部依赖；参数解析失败时降级为本地时间，不抛异常打断 Agent 循环。
/// </summary>
public sealed class TimeTool : IAgentTool
{
    public string Name => "time";

    public string PromptLine(bool direct) =>
        Texts.Get("time.0309") +
        "time({\"timezone\":\"Asia/Shanghai\",\"format\":\"yyyy-MM-dd HH:mm\"})";

    public ToolDefinition GetDefinition(bool direct) => new()
    {
        Name = Name,
        Description = Texts.Get("tooldesc.time"),
        ParametersJson = """
            {"type":"object","properties":{"timezone":{"type":"string","description":"IANA timezone, e.g. Asia/Shanghai; use UTC for UTC; omit for local time"},"format":{"type":"string","description":"Optional .NET date/time format"}}}
            """
    };

    public string NormalizeArguments(string argumentsJson) => ToolArguments.KeepNonEmpty(argumentsJson);

    public bool IsEnabled(AgentRequest request) => request.UseTime;

    public string StatusText(string input) => Texts.Get("time.0310");

    async Task<ToolExecutionResult> IAgentTool.ExecuteAsync(
        string input, AgentRequest request, CancellationToken ct)
        => new() { Observation = await ExecuteAsync(input, ct) };

    /// <summary>
    /// 执行时间查询。
    /// 参数支持三种形式：
    ///   1. 空 / "now"           → 本地时间
    ///   2. "utc" / "UTC"        → UTC 时间
    ///   3. JSON：{"timezone":"Asia/Shanghai","format":"yyyy-MM-dd HH:mm:ss"}
    ///      timezone 为空表示本地；format 为空使用内置可读格式。
    /// </summary>
    public Task<string> ExecuteAsync(string arguments, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var (timeZoneId, format) = ParseArguments(arguments);
        var now = DateTimeOffset.Now;

        string zoneLabel;
        DateTimeOffset target;
        if (string.Equals(timeZoneId, "utc", StringComparison.OrdinalIgnoreCase))
        {
            target = now.ToUniversalTime();
            zoneLabel = "UTC";
        }
        else if (!string.IsNullOrWhiteSpace(timeZoneId))
        {
            try
            {
                var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
                target = TimeZoneInfo.ConvertTime(now, zone);
                zoneLabel = zone.Id;
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                target = now;
                zoneLabel = Texts.Format("time.0311", timeZoneId);
            }
        }
        else
        {
            target = now;
            zoneLabel = Texts.Get("time.0312");
        }

        var fmt = string.IsNullOrWhiteSpace(format) ? DefaultFormat : format;
        string formatted;
        try
        {
            formatted = target.ToString(fmt, CultureInfo.InvariantCulture);
        }
        catch (FormatException)
        {
            formatted = target.ToString(DefaultFormat, CultureInfo.InvariantCulture);
        }

        var offset = target.Offset;
        var offsetText = offset == TimeSpan.Zero
            ? "UTC+00:00"
            : $"UTC{(offset.TotalHours >= 0 ? "+" : "-")}{Math.Abs(offset.TotalHours):00}:{Math.Abs(offset.Minutes):00}";
        var weekday = target.ToString("dddd", new CultureInfo("zh-CN"));

        var result = Texts.Format("time.0313", zoneLabel, offsetText, formatted, weekday) +
                     $"ISO 8601：{target:yyyy-MM-ddTHH:mm:sszzz}\n" +
                     Texts.Format("time.0314", target.ToUnixTimeSeconds());
        return Task.FromResult(result);
    }

    private const string DefaultFormat = "yyyy-MM-dd HH:mm:ss";

    private static (string? TimeZone, string? Format) ParseArguments(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments)) return (null, null);
        var text = arguments.Trim().Trim('"', '\'', '“', '”', '‘', '’');
        if (string.Equals(text, "now", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(text, "local", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(text, Texts.Get("time.0315"), StringComparison.Ordinal))
            return (null, null);

        if (text.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                var zone = root.TryGetProperty("timezone", out var z) ? z.GetString() : null;
                var fmt = root.TryGetProperty("format", out var f) ? f.GetString() : null;
                return (zone, fmt);
            }
            catch (JsonException)
            {
                return (null, null);
            }
        }

        // 裸字符串视为时区名
        return (text, null);
    }
}
