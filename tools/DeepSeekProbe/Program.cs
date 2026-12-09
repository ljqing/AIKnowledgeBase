using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Persistence;
using AIKnowledgeBase.Infrastructure.Security;

// 真实环境探测：读取应用保存的 DeepSeek 配置 + 解密后的 Key，做连通性与问答测试。
var dataDir = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AIKnowledgeBase");
var dbPath = Path.Combine(dataDir, "knowledge.db");

Console.WriteLine($"数据目录: {dataDir}");

using var db = new AppDbContext(dbPath);
var configStore = new SqliteProviderConfigStore(db);
var credentials = new CredentialStore(dataDir);
var api = new OnlineApiService(configStore, credentials);

var (config, apiKey) = await api.LoadDefaultAsync(CancellationToken.None);
if (config is null)
{
    Console.WriteLine("未找到默认 Provider 配置");
    return;
}

Console.WriteLine($"Provider   : {config.DisplayName} ({config.ProviderType})");
Console.WriteLine($"Base URL   : {config.BaseUrl}");
Console.WriteLine($"Model      : {config.DefaultModel}");
Console.WriteLine($"API Key    : {(string.IsNullOrWhiteSpace(apiKey) ? "未配置" : $"已加载（{apiKey.Length} 字符，前缀 {apiKey[..Math.Min(6, apiKey.Length)]}***）")}");
Console.WriteLine();

// 1) 连通性测试：GET /models
Console.WriteLine("== 测试 1：连通性 GET /models ==");
var (ok, msg) = await api.TestAsync(config.BaseUrl!, apiKey, CancellationToken.None);
Console.WriteLine($"结果: {(ok ? "成功" : "失败")} - {msg}");
Console.WriteLine();

// 2) 问答测试：走生产 OnlineInferenceEngine 的流式链路
Console.WriteLine("== 测试 2：流式问答 POST /chat/completions ==");
var engine = new OnlineInferenceEngine(api);
var request = new ChatRequest
{
    Question = "请用一句话说明你是谁。",
    History = Array.Empty<ChatMessage>(),
    Context = Array.Empty<SearchResult>()
};

var answer = new System.Text.StringBuilder();
try
{
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    await foreach (var token in engine.GenerateAsync(request, cts.Token))
    {
        answer.Append(token);
        Console.Write(token);
    }
    Console.WriteLine();
    Console.WriteLine($"结果: 成功，共 {answer.Length} 字符");
}
catch (Exception ex)
{
    Console.WriteLine($"结果: 失败 - {ex.GetType().Name}: {ex.Message}");
}
