namespace AIKnowledgeBase.Infrastructure.Tools;

using System.Text;
using System.Text.Json;
using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;

/// <summary>
/// IP 归属地查询工具：供 Agent 通过 Action: ip() 调用。
/// 无参查询本机公网 IP，也可 ip(8.8.8.8) 查询指定 IP；使用 ip-api.com 免费中文接口，无需密钥。
/// 网络失败时返回可读文本，不抛异常打断 Agent 循环。
/// </summary>
public class IpLookupTool : IAgentTool
{
    public string Name => "ip";

    public string PromptLine(bool direct) => Texts.Get("iplookup.prompt");

    public ToolDefinition GetDefinition(bool direct) => new()
    {
        Name = Name,
        Description = Texts.Get("tooldesc.ip"),
        ParametersJson = """
            {"type":"object","properties":{"ip":{"type":"string","description":"IP address to look up; omit for this machine's public IP"}}}
            """
    };

    public string NormalizeArguments(string argumentsJson)
        => ToolArguments.ExtractText(argumentsJson, "ip", "query", "input");

    public bool IsEnabled(AgentRequest request) => request.UseIpLookup;

    public string StatusText(string input) => Texts.Get("iplookup.status");

    async Task<ToolExecutionResult> IAgentTool.ExecuteAsync(
        string input, AgentRequest request, CancellationToken ct)
        => new() { Observation = await ExecuteAsync(input, ct) };

    public virtual async Task<string> ExecuteAsync(string arguments, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var (ip, label) = ParseArguments(arguments);
        // ip-api.com 免费版仅开放 HTTP（HTTPS 返回 403），lang=zh-CN 直接返回中文字段
        var url = (string.IsNullOrWhiteSpace(ip)
            ? "http://ip-api.com/json/"
            : $"http://ip-api.com/json/{Uri.EscapeDataString(ip)}")
            + "?lang=zh-CN&fields=status,message,country,regionName,city,lat,lon,timezone,isp,query";

        try
        {
            using var client = ToolHttpClient.Create();
            using var response = await client.GetAsync(url, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return Texts.Format("iplookup.httpError", (int)response.StatusCode);

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("status", out var status) &&
                !string.Equals(status.GetString(), "success", StringComparison.OrdinalIgnoreCase))
                return Texts.Format("iplookup.apiError", Get(root, "message"));

            var queriedIp = Get(root, "query");
            var country = Get(root, "country");
            var region = Get(root, "regionName");
            var city = Get(root, "city");
            var lat = Get(root, "lat");
            var lon = Get(root, "lon");
            var timezone = Get(root, "timezone");
            var org = Get(root, "isp");

            var sb = new StringBuilder();
            sb.AppendLine(Texts.Format("iplookup.title", label, queriedIp));
            sb.AppendLine(Texts.Format("iplookup.location", $"{country} {region} {city}".Trim()));
            if (!string.IsNullOrWhiteSpace(lat) && !string.IsNullOrWhiteSpace(lon))
                sb.AppendLine(Texts.Format("iplookup.coords", lat, lon));
            if (!string.IsNullOrWhiteSpace(timezone)) sb.AppendLine(Texts.Format("iplookup.timezone", timezone));
            if (!string.IsNullOrWhiteSpace(org)) sb.AppendLine(Texts.Format("iplookup.isp", org));
            return sb.ToString().TrimEnd();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Texts.Format("iplookup.fail", ex.Message);
        }
    }

    private static (string? Ip, string Label) ParseArguments(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments)) return (null, Texts.Get("iplookup.labelLocal"));
        var text = arguments.Trim().Trim('"', '\'', '“', '”', '‘', '’');
        if (text is "my" or "local" or "本机" or "当前" or "我的" or "自己")
            return (null, Texts.Get("iplookup.labelLocal"));
        if (text.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("ip", out var ipEl))
                {
                    var value = ipEl.GetString();
                    return string.IsNullOrWhiteSpace(value)
                        ? (null, Texts.Get("iplookup.labelLocal")) : (value, Texts.Get("iplookup.labelSpecific"));
                }
            }
            catch (JsonException) { /* 非法 JSON 当作裸 IP 处理 */ }
        }
        return (text, Texts.Get("iplookup.labelSpecific"));
    }

    private static string Get(JsonElement root, string name)
        => root.TryGetProperty(name, out var el) && el.ValueKind != JsonValueKind.Null
            ? el.ToString() : "";

    /// <summary>国家/地区名中文化：映射表放在外部资源文件，代码只负责查表。</summary>
    internal static string CountryZh(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return Texts.Get("iplookup.unknownRegion");
        var key = "country." + name.Trim().ToLowerInvariant();
        return Texts.Contains(key) ? Texts.Get(key) : name;
    }
}
