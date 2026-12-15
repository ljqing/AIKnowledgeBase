namespace AIKnowledgeBase.Infrastructure.AI;

using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Core;

/// <summary>
/// Ollama HTTP API 薄封装：模型列表、流式拉取、删除。
/// HttpClient 由外部注入（设置 BaseAddress），便于用 stub handler 测试。
/// </summary>
public sealed class OllamaClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _http;

    public OllamaClient(HttpClient http)
    {
        _http = http;
        _http.BaseAddress ??= new Uri("http://localhost:11434/");
        _http.DefaultRequestHeaders.Accept.Clear();
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    /// <summary>GET /api/tags — 已安装模型列表。</summary>
    public async Task<IReadOnlyList<InstalledModel>> ListInstalledAsync(CancellationToken ct)
    {
        using var response = await _http.GetAsync("api/tags", ct);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

        var result = new List<InstalledModel>();
        if (!doc.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var item in models.EnumerateArray())
        {
            var name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
            if (string.IsNullOrWhiteSpace(name))
                continue;

            var size = item.TryGetProperty("size", out var s) && s.TryGetInt64(out var sv) ? sv : 0;
            var digest = item.TryGetProperty("digest", out var d) ? d.GetString() : null;
            var modified = item.TryGetProperty("modified_at", out var m) && m.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(m.GetString(), out var mv)
                    ? mv
                    : DateTimeOffset.MinValue;

            result.Add(new InstalledModel
            {
                ModelTag = name!,
                SizeBytes = size,
                Digest = digest,
                ModifiedAt = modified
            });
        }

        return result;
    }

    /// <summary>
    /// POST /api/pull — 流式拉取模型，逐条 yield 进度。
    /// Ollama 返回 NDJSON，每条含 status / completed / total；success 表示结束。
    /// </summary>
    public async IAsyncEnumerable<DownloadProgress> PullAsync(
        string modelTag,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new { name = modelTag, stream = true });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");

        using var request = new HttpRequestMessage(HttpMethod.Post, "api/pull") { Content = content };
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null)
                break;
            if (string.IsNullOrWhiteSpace(line))
                continue;

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                throw new InvalidOperationException(Texts.Format("ollama.0204", error.GetString()));

            var status = root.TryGetProperty("status", out var s) ? s.GetString() ?? string.Empty : string.Empty;
            var completed = root.TryGetProperty("completed", out var c) && c.TryGetInt64(out var cv) ? cv : 0;
            var total = root.TryGetProperty("total", out var t) && t.TryGetInt64(out var tv) ? tv : 0;

            var percent = total > 0 ? Math.Min(100d, completed * 100d / total) : 0d;

            yield return new DownloadProgress
            {
                ModelTag = modelTag,
                Stage = status,
                BytesDownloaded = completed,
                TotalBytes = total,
                Percent = percent
            };

            if (status.Equals("success", StringComparison.OrdinalIgnoreCase))
                yield break;
        }

        ct.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// POST /api/chat — 流式对话（仅文本增量）。Ollama 返回 NDJSON，
    /// 保留给只需要文本输出的调用方；带原生工具调用请使用 <see cref="ChatEventsAsync"/>。
    /// </summary>
    public async IAsyncEnumerable<string> ChatAsync(
        string modelTag,
        IReadOnlyList<ChatMessage> messages,
        [EnumeratorCancellation] CancellationToken ct,
        string? systemPrompt = null)
    {
        await foreach (var ev in ChatEventsAsync(modelTag, messages, ct, systemPrompt,
            Array.Empty<ToolDefinition>()).ConfigureAwait(false))
        {
            if (ev is InferenceTextDelta delta)
                yield return delta.Text;
        }
    }

    /// <summary>
    /// POST /api/chat — 支持原生工具定义的流式对话。每帧 message.content 为文本增量，
    /// message.tool_calls 为完整工具调用（arguments 在 Ollama 协议里是 JSON 对象）。
    /// </summary>
    public async IAsyncEnumerable<InferenceEvent> ChatEventsAsync(
        string modelTag,
        IReadOnlyList<ChatMessage> messages,
        [EnumeratorCancellation] CancellationToken ct,
        string? systemPrompt = null,
        IReadOnlyList<ToolDefinition>? tools = null)
    {
        var payloadMessages = new List<object>();
        if (!string.IsNullOrWhiteSpace(systemPrompt))
            payloadMessages.Add(new { role = "system", content = systemPrompt });
        foreach (var m in messages)
            payloadMessages.Add(BuildPayloadMessage(m));

        var payloadDict = new Dictionary<string, object?>
        {
            ["model"] = modelTag,
            ["messages"] = payloadMessages,
            ["stream"] = true
        };
        if (tools is { Count: > 0 })
        {
            payloadDict["tools"] = tools.Select(t => new Dictionary<string, object?>
            {
                ["type"] = "function",
                ["function"] = new Dictionary<string, object?>
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["parameters"] = FunctionToolJson.ParseSchema(t.ParametersJson)
                }
            }).ToList();
        }

        var payload = JsonSerializer.Serialize(payloadDict,
            new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/chat") { Content = content };
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException(Texts.Format("ollama.0205", (int)response.StatusCode, body));
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var callCounter = 0;

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                throw new InvalidOperationException(Texts.Format("ollama.0206", error.GetString()));

            if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
            {
                if (message.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
                {
                    var token = c.GetString();
                    if (!string.IsNullOrEmpty(token))
                        yield return new InferenceTextDelta(token);
                }

                if (message.TryGetProperty("tool_calls", out var toolCalls) &&
                    toolCalls.ValueKind == JsonValueKind.Array)
                {
                    foreach (var call in toolCalls.EnumerateArray())
                    {
                        var invocation = ParseToolCall(call, ref callCounter);
                        if (invocation is not null)
                            yield return new InferenceToolCall(invocation);
                    }
                }
            }

            if (root.TryGetProperty("done", out var done) && done.ValueKind == JsonValueKind.True)
                yield break;
        }

        ct.ThrowIfCancellationRequested();
    }

    private static object BuildPayloadMessage(ChatMessage m)
    {
        if (m.Role == MessageRole.Tool)
        {
            var toolMessage = new Dictionary<string, object?>
            {
                ["role"] = "tool",
                ["content"] = m.Content
            };
            if (!string.IsNullOrWhiteSpace(m.ToolName))
                toolMessage["tool_name"] = m.ToolName;
            return toolMessage;
        }

        if (m.Role == MessageRole.Assistant && m.ToolCalls.Count > 0)
        {
            return new Dictionary<string, object?>
            {
                ["role"] = "assistant",
                ["content"] = m.Content ?? "",
                ["tool_calls"] = m.ToolCalls.Select(c => new Dictionary<string, object?>
                {
                    ["function"] = new Dictionary<string, object?>
                    {
                        ["name"] = c.Name,
                        ["arguments"] = FunctionToolJson.ParseArgumentsObject(c.ArgumentsJson)
                    }
                }).ToList()
            };
        }

        return new Dictionary<string, object?>
        {
            ["role"] = m.Role == MessageRole.User ? "user" : "assistant",
            ["content"] = m.Content
        };
    }

    private static ToolInvocation? ParseToolCall(JsonElement call, ref int callCounter)
    {
        if (call.ValueKind != JsonValueKind.Object ||
            !call.TryGetProperty("function", out var fn) ||
            fn.ValueKind != JsonValueKind.Object)
            return null;

        var name = fn.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
            ? n.GetString()?.Trim() ?? ""
            : "";
        if (name.Length == 0) return null;

        var arguments = "{}";
        if (fn.TryGetProperty("arguments", out var args))
        {
            if (args.ValueKind == JsonValueKind.Object)
                arguments = args.GetRawText();
            else if (args.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(args.GetString()))
                arguments = args.GetString()!;
        }

        var id = call.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
            ? idEl.GetString()?.Trim() ?? ""
            : "";
        if (id.Length == 0) id = $"call_{callCounter}";
        callCounter++;

        return new ToolInvocation { Id = id, Name = name, ArgumentsJson = arguments };
    }

    /// <summary>DELETE /api/delete — 删除本地模型。</summary>
    public async Task DeleteAsync(string modelTag, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new { name = modelTag });
        using var request = new HttpRequestMessage(HttpMethod.Delete, "api/delete")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// POST /api/create — 由本地 GGUF 文件创建模型（下载后注册到推理引擎）。
    /// Ollama 会以文件副本形式纳入自身模型存储，path 需为服务端可访问的绝对路径。
    /// </summary>
    public async Task CreateFromGgufAsync(string modelTag, string ggufAbsolutePath, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            name = modelTag,
            modelfile = $"FROM {ggufAbsolutePath}"
        });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/create") { Content = content };
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// POST /api/embed — 批量文本向量化（Ollama 新版原生端点）。
    /// 返回 float[][]；失败时抛出，由上层降级到关键词检索。
    /// </summary>
    public async Task<float[][]> EmbedAsync(string model, IReadOnlyList<string> texts, CancellationToken ct)
    {
        if (texts.Count == 0) return Array.Empty<float[]>();

        var payload = JsonSerializer.Serialize(new { model, input = texts });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/embed") { Content = content };
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        if (!doc.RootElement.TryGetProperty("embeddings", out var arr) || arr.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException(Texts.Get("ollama.0207"));

        var result = new float[arr.GetArrayLength()][];
        var i = 0;
        foreach (var vector in arr.EnumerateArray())
        {
            var values = new List<float>();
            foreach (var v in vector.EnumerateArray())
                values.Add(v.GetSingle());
            result[i++] = values.ToArray();
        }
        return result;
    }
}
