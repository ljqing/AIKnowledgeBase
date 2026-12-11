namespace AIKnowledgeBase.Infrastructure.AI;

using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Core;

/// <summary>
/// 在线 Embedding：走 OpenAI 兼容 POST {BaseUrl}/embeddings。
/// 若所用 Provider 不支持该端点（如 DeepSeek），会抛错，由上层降级到关键词检索。
/// </summary>
public sealed class OnlineEmbeddingProvider : IEmbeddingProvider
{
    private readonly OnlineApiService _api;
    private readonly HttpClient _http;
    private int _dimensions;

    public EmbeddingKind Kind => EmbeddingKind.Online;

    public int Dimensions => _dimensions;

    public OnlineEmbeddingProvider(OnlineApiService api, HttpClient? http = null)
    {
        _api = api;
        _http = http ?? new HttpClient();
    }

    public async Task<float[][]> EmbedAsync(IEnumerable<string> texts, CancellationToken ct)
    {
        var list = texts.ToList();
        if (list.Count == 0) return Array.Empty<float[]>();

        var (config, apiKey) = await _api.LoadDefaultAsync(ct);
        if (config is null || string.IsNullOrWhiteSpace(config.BaseUrl))
            throw new InvalidOperationException(Texts.Get("onlineembedding.0218"));

        var payload = JsonSerializer.Serialize(new { model = config.DefaultModel, input = list });
        using var req = new HttpRequestMessage(HttpMethod.Post, TrimEnd(config.BaseUrl) + "/embeddings")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException(Texts.Format("onlineembedding.0219", (int)resp.StatusCode, Truncate(body)));
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException(Texts.Get("onlineembedding.0220"));

        // OpenAI 按 index 返回，需还原顺序
        var result = new Dictionary<int, float[]>();
        foreach (var item in arr.EnumerateArray())
        {
            var index = item.TryGetProperty("index", out var idx) && idx.TryGetInt32(out var iv) ? iv : result.Count;
            var values = new List<float>();
            if (item.TryGetProperty("embedding", out var emb) && emb.ValueKind == JsonValueKind.Array)
                foreach (var v in emb.EnumerateArray())
                    values.Add(v.GetSingle());
            result[index] = values.ToArray();
        }

        var vectors = Enumerable.Range(0, list.Count)
            .Select(i => result.TryGetValue(i, out var v) ? v : Array.Empty<float>())
            .ToArray();

        var dim = vectors.FirstOrDefault(v => v is { Length: > 0 })?.Length ?? 0;
        if (dim > 0) _dimensions = dim;
        return vectors;
    }

    private static string TrimEnd(string url) => url.TrimEnd('/');
    private static string Truncate(string s) => s.Length > 200 ? s[..200] : s;
}
