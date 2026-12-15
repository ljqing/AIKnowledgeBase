namespace AIKnowledgeBase.Infrastructure.Tools;

using System.Text.Json;

/// <summary>原生函数调用参数（JSON 对象）到现有工具输入文本的通用转换。</summary>
internal static class ToolArguments
{
    /// <summary>从 JSON 对象中按候选键提取文本；裸字符串或非 JSON 文本原样返回。</summary>
    public static string ExtractText(string? argumentsJson, params string[] keys)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return "";
        var text = argumentsJson.Trim();

        if (text.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var key in keys)
                    {
                        if (doc.RootElement.TryGetProperty(key, out var element))
                            return ElementText(element);
                    }
                    foreach (var property in doc.RootElement.EnumerateObject())
                    {
                        foreach (var key in keys)
                        {
                            if (string.Equals(property.Name, key, StringComparison.OrdinalIgnoreCase))
                                return ElementText(property.Value);
                        }
                    }
                    return "";
                }
            }
            catch (JsonException)
            {
                // 非法 JSON 当普通文本处理
            }
        }

        return Unquote(text);
    }

    /// <summary>保留非空参数对象/文本；空对象与空串归一化为空。</summary>
    public static string KeepNonEmpty(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return "";
        var text = argumentsJson.Trim();
        if (text is "{}" or "[]") return "";
        return Unquote(text);
    }

    private static string ElementText(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString() ?? "",
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        _ => element.GetRawText()
    };

    private static string Unquote(string text)
    {
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"')
        {
            try
            {
                return JsonSerializer.Deserialize<string>(text) ?? "";
            }
            catch (JsonException)
            {
                // 非法 JSON 字符串按原文返回
            }
        }
        return text;
    }
}
