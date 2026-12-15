namespace AIKnowledgeBase.Infrastructure.Tools;

using System.Globalization;
using System.Text;
using System.Text.Json;
using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;

/// <summary>
/// 天气查询工具：供 Agent 通过 Action: weather(北京) 调用。
/// 先用 Open-Meteo geocoding 把城市/地址解析为经纬度，再查询当前天气；无需 API 密钥。
/// 失败时返回可读文本，不抛异常打断 Agent 循环。
/// </summary>
public class WeatherTool : IAgentTool
{
    public string Name => "weather";

    public string PromptLine(bool direct) => Texts.Get("weather.prompt");

    public ToolDefinition GetDefinition(bool direct) => new()
    {
        Name = Name,
        Description = Texts.Get("tooldesc.weather"),
        ParametersJson = """
            {"type":"object","properties":{"city":{"type":"string","description":"City or address to look up the weather for"}},"required":["city"]}
            """
    };

    public string NormalizeArguments(string argumentsJson)
        => ToolArguments.ExtractText(argumentsJson, "city", "address", "location", "地址", "城市", "query", "input");

    public bool IsEnabled(AgentRequest request) => request.UseWeather;

    public string StatusText(string input) => Texts.Format("weather.status", input);

    async Task<ToolExecutionResult> IAgentTool.ExecuteAsync(
        string input, AgentRequest request, CancellationToken ct)
        => new() { Observation = await ExecuteAsync(input, ct) };

    public virtual async Task<string> ExecuteAsync(string arguments, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var city = ParseArguments(arguments);
        if (string.IsNullOrWhiteSpace(city))
            return Texts.Get("weather.noCity");

        try
        {
            using var client = ToolHttpClient.Create();
            var geoUrl = "https://geocoding-api.open-meteo.com/v1/search?name=" +
                         Uri.EscapeDataString(city) + "&count=1&language=zh&format=json";
            using var geoResponse = await client.GetAsync(geoUrl, ct).ConfigureAwait(false);
            if (!geoResponse.IsSuccessStatusCode)
                return Texts.Format("weather.geoHttpError", (int)geoResponse.StatusCode);
            var geoJson = await geoResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var geoDoc = JsonDocument.Parse(geoJson);
            if (!geoDoc.RootElement.TryGetProperty("results", out var results) ||
                results.GetArrayLength() == 0)
                return Texts.Format("weather.cityNotFound", city);

            var place = results[0];
            var lat = place.GetProperty("latitude").GetDouble();
            var lon = place.GetProperty("longitude").GetDouble();
            var name = Get(place, "name");
            var country = IpLookupTool.CountryZh(Get(place, "country"));

            var latText = lat.ToString("0.####", CultureInfo.InvariantCulture);
            var lonText = lon.ToString("0.####", CultureInfo.InvariantCulture);
            var forecastUrl = "https://api.open-meteo.com/v1/forecast" +
                              $"?latitude={latText}&longitude={lonText}" +
                              "&current=temperature_2m,relative_humidity_2m,weather_code,wind_speed_10m" +
                              "&timezone=auto";
            using var forecastResponse = await client.GetAsync(forecastUrl, ct).ConfigureAwait(false);
            if (!forecastResponse.IsSuccessStatusCode)
                return Texts.Format("weather.forecastHttpError", (int)forecastResponse.StatusCode);
            var forecastJson = await forecastResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var forecastDoc = JsonDocument.Parse(forecastJson);
            if (!forecastDoc.RootElement.TryGetProperty("current", out var current))
                return Texts.Get("weather.noCurrent");

            var temperature = current.GetProperty("temperature_2m").GetDouble();
            var humidity = current.GetProperty("relative_humidity_2m").GetInt32();
            var code = current.GetProperty("weather_code").GetInt32();
            var wind = current.GetProperty("wind_speed_10m").GetDouble();

            var sb = new StringBuilder();
            var placeName = string.IsNullOrWhiteSpace(name) ? city : name;
            var countryLabel = string.IsNullOrWhiteSpace(country) ? "" : $"（{country}）";
            sb.AppendLine(Texts.Format("weather.title", placeName, countryLabel));
            sb.AppendLine(Texts.Format("weather.condition", Describe(code)));
            sb.AppendLine(Texts.Format("weather.temperature", temperature));
            sb.AppendLine(Texts.Format("weather.humidity", humidity));
            sb.AppendLine(Texts.Format("weather.wind", wind));
            var observed = Get(current, "time");
            if (!string.IsNullOrWhiteSpace(observed)) sb.AppendLine(Texts.Format("weather.observed", observed));
            return sb.ToString().TrimEnd();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Texts.Format("weather.fail", ex.Message);
        }
    }

    private static string ParseArguments(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments)) return "";
        var text = arguments.Trim().Trim('"', '\'', '“', '”', '‘', '’');
        if (text.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                foreach (var key in new[] { "city", "address", "location", "地址", "城市" })
                    if (doc.RootElement.TryGetProperty(key, out var el))
                        return el.GetString() ?? "";
            }
            catch (JsonException) { /* 非法 JSON 当作裸地址处理 */ }
        }
        return text;
    }

    private static string Get(JsonElement element, string name)
        => element.TryGetProperty(name, out var el) && el.ValueKind != JsonValueKind.Null
            ? el.ToString() : "";

    /// <summary>天气代码对应的中文描述放在外部资源文件，未收录时按通用格式返回。</summary>
    private static string Describe(int code)
    {
        var key = "weather.code." + code;
        return Texts.Contains(key) ? Texts.Get(key) : Texts.Format("weather.codeUnknown", code);
    }
}
