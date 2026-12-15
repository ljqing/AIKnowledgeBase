namespace AIKnowledgeBase.Infrastructure.AI;

using System.Collections.Generic;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Core;

/// <summary>
/// 在线推理引擎：读取设置页保存的默认 Provider 配置，走 OpenAI 兼容的
/// POST {BaseUrl}/chat/completions（stream=true），支持文本增量与原生工具调用增量。
/// </summary>
public sealed class OnlineInferenceEngine : IInferenceEngine
{
    private readonly OnlineApiService _api;
    private readonly HttpClient _http;
    private readonly IAppLogger _log;

    public EngineKind Kind => EngineKind.Online;

    /// <param name="http">可注入以便测试替换传输层；生产由 DI 提供默认实例。</param>
    public OnlineInferenceEngine(OnlineApiService api, HttpClient? http = null, IAppLogger? logger = null)
    {
        _api = api;
        _http = http ?? new HttpClient();
        _log = logger ?? NullAppLogger.Instance;
    }

    public async IAsyncEnumerable<string> GenerateAsync(
        ChatRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var ev in GenerateEventsAsync(request, ct).ConfigureAwait(false))
        {
            if (ev is InferenceTextDelta delta)
                yield return delta.Text;
        }
    }

    public async IAsyncEnumerable<InferenceEvent> GenerateEventsAsync(
        ChatRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var (config, apiKey) = await _api.LoadDefaultAsync(ct);
        if (config is null || string.IsNullOrWhiteSpace(config.BaseUrl))
            throw new InvalidOperationException(Texts.Get("onlineinference.0221"));
        if (string.IsNullOrWhiteSpace(config.DefaultModel))
            throw new InvalidOperationException(Texts.Get("onlineinference.0222"));

        _log.Info("Inference", Texts.Format("log.inference.start", config.DefaultModel));
        var messages = BuildMessages(request);
        var payload = BuildPayload(config.DefaultModel, messages, request);

        using var req = new HttpRequestMessage(HttpMethod.Post, TrimEnd(config.BaseUrl) + "/chat/completions")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            _log.Error("Inference", Texts.Format("log.inference.http", (int)resp.StatusCode));
            throw new HttpRequestException(
                Texts.Format("onlineinference.0223", (int)resp.StatusCode, ExtractError(body)));
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var toolCalls = new SortedDictionary<int, ToolCallBuilder>();

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null) break;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

            var data = line[5..].Trim();
            if (data.Length == 0) continue;
            if (data == "[DONE]") break;

            string? token = null;
            try
            {
                using var doc = JsonDocument.Parse(data);
                if (!doc.RootElement.TryGetProperty("choices", out var choices) ||
                    choices.ValueKind != JsonValueKind.Array)
                    continue;
                var first = choices.EnumerateArray().FirstOrDefault();
                if (first.ValueKind != JsonValueKind.Object ||
                    !first.TryGetProperty("delta", out var delta) ||
                    delta.ValueKind != JsonValueKind.Object)
                    continue;

                if (delta.TryGetProperty("content", out var content) &&
                    content.ValueKind == JsonValueKind.String)
                {
                    token = content.GetString();
                }

                if (delta.TryGetProperty("tool_calls", out var calls) &&
                    calls.ValueKind == JsonValueKind.Array)
                {
                    var position = 0;
                    foreach (var call in calls.EnumerateArray())
                    {
                        AccumulateToolCall(toolCalls, call, position);
                        position++;
                    }
                }
            }
            catch (JsonException)
            {
                // 单帧解析失败不影响后续帧，跳过即可
            }

            if (!string.IsNullOrEmpty(token))
                yield return new InferenceTextDelta(token);
        }

        foreach (var (index, builder) in toolCalls)
        {
            var name = builder.Name.ToString().Trim();
            if (name.Length == 0) continue;
            var id = builder.Id.ToString().Trim();
            yield return new InferenceToolCall(new ToolInvocation
            {
                Id = id.Length == 0 ? $"call_{index}" : id,
                Name = name,
                ArgumentsJson = builder.Arguments.Length == 0 ? "{}" : builder.Arguments.ToString()
            });
        }
    }

    private static void AccumulateToolCall(
        SortedDictionary<int, ToolCallBuilder> calls, JsonElement call, int position)
    {
        if (call.ValueKind != JsonValueKind.Object) return;
        var index = call.TryGetProperty("index", out var idx) && idx.TryGetInt32(out var i)
            ? i
            : position;
        if (!calls.TryGetValue(index, out var builder))
        {
            builder = new ToolCallBuilder();
            calls[index] = builder;
        }

        if (call.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
        {
            var value = id.GetString();
            if (!string.IsNullOrEmpty(value) && builder.Id.Length == 0)
                builder.Id.Append(value);
        }

        if (!call.TryGetProperty("function", out var fn) || fn.ValueKind != JsonValueKind.Object)
            return;

        if (fn.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
            builder.Name.Append(name.GetString());
        if (fn.TryGetProperty("arguments", out var args))
        {
            if (args.ValueKind == JsonValueKind.String)
                builder.Arguments.Append(args.GetString());
            else if (args.ValueKind == JsonValueKind.Object)
                builder.Arguments.Append(args.GetRawText());
        }
    }

    private sealed class ToolCallBuilder
    {
        public StringBuilder Id { get; } = new();
        public StringBuilder Name { get; } = new();
        public StringBuilder Arguments { get; } = new();
    }

    private static string BuildPayload(string model, object[] messages, ChatRequest request)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["messages"] = messages,
            ["stream"] = true
        };

        if (request.Tools.Count > 0)
        {
            payload["tools"] = request.Tools.Select(t => new Dictionary<string, object?>
            {
                ["type"] = "function",
                ["function"] = new Dictionary<string, object?>
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["parameters"] = FunctionToolJson.ParseSchema(t.ParametersJson)
                }
            }).ToList();
            if (!string.IsNullOrWhiteSpace(request.ToolChoice))
                payload["tool_choice"] = request.ToolChoice;
        }

        return JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
    }

    /// <summary>组装 OpenAI 消息：系统提示（含检索片段）+ 历史（含工具调用与结果）+ 当前问题。</summary>
    private static object[] BuildMessages(ChatRequest request)
    {
        var system = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
            system.AppendLine(request.SystemPrompt);

        if (request.Context.Count > 0)
        {
            system.AppendLine();
            system.AppendLine(Texts.Get("onlineinference.0224"));
            for (var i = 0; i < request.Context.Count; i++)
            {
                var chunk = request.Context[i].Chunk;
                var loc = string.IsNullOrWhiteSpace(chunk.SourceLocation) ? "" : $"（{chunk.SourceLocation}）";
                system.AppendLine(Texts.Format("onlineinference.0225", i + 1, chunk.DocumentName ?? Texts.Get("common.defaultDocument"), loc, chunk.Content));
            }
        }

        var list = new List<object>();
        if (system.Length > 0)
            list.Add(new { role = "system", content = system.ToString().TrimEnd() });

        foreach (var m in request.History)
        {
            if (m.Role == MessageRole.Tool)
            {
                list.Add(new Dictionary<string, object?>
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = m.ToolCallId ?? "",
                    ["content"] = m.Content
                });
                continue;
            }

            if (m.Role == MessageRole.Assistant && m.ToolCalls.Count > 0)
            {
                list.Add(new Dictionary<string, object?>
                {
                    ["role"] = "assistant",
                    ["content"] = string.IsNullOrEmpty(m.Content) ? null : m.Content,
                    ["tool_calls"] = m.ToolCalls.Select(c => new Dictionary<string, object?>
                    {
                        ["id"] = c.Id,
                        ["type"] = "function",
                        ["function"] = new Dictionary<string, object?>
                        {
                            ["name"] = c.Name,
                            ["arguments"] = string.IsNullOrWhiteSpace(c.ArgumentsJson) ? "{}" : c.ArgumentsJson
                        }
                    }).ToList()
                });
                continue;
            }

            list.Add(new { role = m.Role == MessageRole.User ? "user" : "assistant", content = m.Content });
        }

        if (!string.IsNullOrEmpty(request.Question))
            list.Add(new { role = "user", content = request.Question });
        return list.ToArray();
    }

    private static string TrimEnd(string url) => url.EndsWith('/') ? url.TrimEnd('/') : url;

    private static string ExtractError(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return Texts.Get("onlineinference.0226");
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.String) return err.GetString() ?? body;
                if (err.ValueKind == JsonValueKind.Object &&
                    err.TryGetProperty("message", out var msg) &&
                    msg.ValueKind == JsonValueKind.String)
                    return msg.GetString() ?? body;
            }
        }
        catch (JsonException) { /* 非 JSON 直接截断返回 */ }
        return body.Length > 300 ? body[..300] : body;
    }
}
