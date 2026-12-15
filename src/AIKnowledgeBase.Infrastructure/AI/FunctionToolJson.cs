namespace AIKnowledgeBase.Infrastructure.AI;

using System.Text.Json;
using System.Text.Json.Nodes;
using AIKnowledgeBase.Core.Models;

/// <summary>原生函数调用协议里 JSON Schema / 参数对象的序列化辅助。</summary>
internal static class FunctionToolJson
{
    /// <summary>解析工具参数 Schema 为 JSON 对象节点；缺失或非法时回退到无参数对象 Schema。</summary>
    public static JsonNode ParseSchema(string? schemaJson)
    {
        if (!string.IsNullOrWhiteSpace(schemaJson))
        {
            try
            {
                if (JsonNode.Parse(schemaJson) is JsonObject obj) return obj;
            }
            catch (JsonException)
            {
                // 回退默认 Schema
            }
        }
        return JsonNode.Parse(ToolDefinition.DefaultParametersJson)!;
    }

    /// <summary>把工具调用的字符串参数解析为 JSON 对象节点（Ollama 协议要求 arguments 是对象）。</summary>
    public static JsonNode ParseArgumentsObject(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return new JsonObject();
        try
        {
            if (JsonNode.Parse(argumentsJson) is JsonObject obj) return obj;
        }
        catch (JsonException)
        {
            // 非法 JSON 兜底为 input 文本
        }
        return new JsonObject { ["input"] = argumentsJson };
    }
}
