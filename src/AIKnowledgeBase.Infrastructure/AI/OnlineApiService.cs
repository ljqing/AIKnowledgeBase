namespace AIKnowledgeBase.Infrastructure.AI;

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.Security;
using AIKnowledgeBase.Core;

/// <summary>在线 API 配置服务：Provider 配置落库、API Key 走系统凭据存储、连通性测试。</summary>
public sealed class OnlineApiService
{
    private readonly IProviderConfigStore _store;
    private readonly ICredentialStore _credentials;

    public OnlineApiService(IProviderConfigStore store, ICredentialStore credentials)
    {
        _store = store;
        _credentials = credentials;
    }

    /// <summary>凭据键：按 Provider Id 隔离，避免多 Provider 串号。</summary>
    private static string KeyRef(Guid providerId) => $"provider:{providerId}:apikey";

    public async Task<(ProviderConfig? Config, string? ApiKey)> LoadDefaultAsync(CancellationToken ct)
    {
        var config = await _store.GetDefaultAsync(ct);
        if (config is null) return (null, null);
        var apiKey = string.IsNullOrWhiteSpace(config.ApiKeyEncrypted)
            ? null
            : await _credentials.GetAsync(config.ApiKeyEncrypted, ct);
        return (config, apiKey);
    }

    public async Task SaveAsync(ProviderConfig config, string? apiKey, CancellationToken ct)
    {
        var keyRef = KeyRef(config.Id);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            await _credentials.DeleteAsync(keyRef, ct);
        }
        else
        {
            await _credentials.SaveAsync(keyRef, apiKey, ct);
        }

        var stored = config with { ApiKeyEncrypted = string.IsNullOrWhiteSpace(apiKey) ? null : keyRef };
        await _store.UpsertAsync(stored, ct);
    }

    /// <summary>
    /// 连通性测试：GET {baseUrl}/models，带 Bearer Key。
    /// OpenAI 兼容 Provider 普遍支持该端点，成功返回即视为地址与密钥有效。
    /// </summary>
    public async Task<(bool Ok, string Message)> TestAsync(string baseUrl, string? apiKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            return (false, Texts.Get("onlineapi.0212"));
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return (false, Texts.Get("onlineapi.0213"));

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            using var req = new HttpRequestMessage(HttpMethod.Get, TrimEnd(baseUrl) + "/models");
            if (!string.IsNullOrWhiteSpace(apiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            using var resp = await http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (resp.IsSuccessStatusCode)
                return (true, Texts.Format("onlineapi.0214", (int)resp.StatusCode));

            // 尽力解析错误体里的 message 字段
            string? detail = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object &&
                    err.TryGetProperty("message", out var msg))
                    detail = msg.GetString();
            }
            catch (JsonException) { /* 非 JSON 响应直接用状态码 */ }

            return (false, Texts.Format("onlineapi.0215", (int)resp.StatusCode, (!string.IsNullOrWhiteSpace(detail) ? "：" + detail : "")));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, Texts.Get("onlineapi.0216"));
        }
        catch (HttpRequestException ex)
        {
            return (false, Texts.Format("onlineapi.0217", ex.Message));
        }
    }

    private static string TrimEnd(string url) => url.EndsWith('/') ? url.TrimEnd('/') : url;
}
