namespace AIKnowledgeBase.Infrastructure.AI;

using System.Collections.Generic;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Core;

/// <summary>
/// 在线推理引擎：读取设置页保存的默认 Provider 配置，走 OpenAI 兼容的
/// POST {BaseUrl}/chat/completions（stream=true），逐 token 流式返回。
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
        var (config, apiKey) = await _api.LoadDefaultAsync(ct);
        if (config is null || string.IsNullOrWhiteSpace(config.BaseUrl))
            throw new InvalidOperationException(Texts.Get("onlineinference.0221"));
        if (string.IsNullOrWhiteSpace(config.DefaultModel))
            throw new InvalidOperationException(Texts.Get("onlineinference.0222"));

        _log.Info("Inference", Texts.Format("log.inference.start", config.DefaultModel));
        var messages = BuildMessages(request);
        var payload = JsonSerializer.Serialize(new
        {
            model = config.DefaultModel,
            messages,
            stream = true
        }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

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

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null) break;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

            var data = line[5..].Trim();
            if (data.Length == 0 || data == "[DONE]") break;

            string? token = null;
            try
            {
                using var doc = JsonDocument.Parse(data);
                var choices = doc.RootElement.GetProperty("choices");
                var first = choices.EnumerateArray().FirstOrDefault();
                if (first.ValueKind == JsonValueKind.Object &&
                    first.TryGetProperty("delta", out var delta) &&
                    delta.ValueKind == JsonValueKind.Object &&
                    delta.TryGetProperty("content", out var content) &&
                    content.ValueKind == JsonValueKind.String)
                {
                    token = content.GetString();
                }
            }
            catch (JsonException)
            {
                // 单帧解析失败不影响后续帧，跳过即可
            }

            if (!string.IsNullOrEmpty(token))
                yield return token;
        }
    }

    /// <summary>组装 OpenAI 消息：系统提示（含检索片段）+ 历史 + 当前问题。</summary>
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
            list.Add(new { role = m.Role == MessageRole.User ? "user" : "assistant", content = m.Content });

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
