namespace AIKnowledgeBase.Tests;

using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Persistence;
using AIKnowledgeBase.Infrastructure.Security;
using Xunit;

/// <summary>
/// 真实 HTTP 往返：本地 HttpListener 模拟 OpenAI 兼容服务，
/// 验证「保存配置 → 引擎读取 → POST /chat/completions → 解析 SSE 流」整条链路。
/// </summary>
public class OnlineInferenceIntegrationTests
{
    [Fact]
    public async Task SavedConfig_ShouldDriveRealHttpChatCompletion()
    {
        var port = 18300 + Random.Shared.Next(0, 300);
        var prefix = $"http://127.0.0.1:{port}/v1/";
        var receivedAuth = "";
        var receivedBody = "";

        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();

        var serverTask = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            receivedAuth = ctx.Request.Headers["Authorization"] ?? "";

            using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
            receivedBody = await reader.ReadToEndAsync();

            if (ctx.Request.Url!.AbsolutePath.EndsWith("/chat/completions"))
            {
                ctx.Response.ContentType = "text/event-stream";
                var bytes = Encoding.UTF8.GetBytes(
                    "data: {\"choices\":[{\"delta\":{\"content\":\"真实\"}}]}\n\n" +
                    "data: {\"choices\":[{\"delta\":{\"content\":\"HTTP 往返成功\"}}]}\n\n" +
                    "data: [DONE]\n\n");
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
            }
            ctx.Response.Close();
        });

        var dir = Path.Combine(Path.GetTempPath(), "aikb-integ-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using (var db = new AppDbContext(":memory:"))
            {
                var api = new OnlineApiService(new SqliteProviderConfigStore(db), new CredentialStore(dir));
                await api.SaveAsync(new ProviderConfig
                {
                    ProviderType = "OpenAI",
                    DisplayName = "LocalMock",
                    BaseUrl = prefix.TrimEnd('/'),
                    DefaultModel = "mock-chat",
                    IsDefault = true
                }, "sk-integ-key", CancellationToken.None);

                var engine = new OnlineInferenceEngine(api, new HttpClient());
                var request = new ChatRequest
                {
                    Question = "测试真实请求",
                    History = Array.Empty<ChatMessage>(),
                    Context = Array.Empty<SearchResult>()
                };

                var text = new StringBuilder();
                await foreach (var t in engine.GenerateAsync(request, CancellationToken.None))
                    text.Append(t);

                Assert.Equal("真实HTTP 往返成功", text.ToString());
                Assert.Equal("Bearer sk-integ-key", receivedAuth);
                using var body = JsonDocument.Parse(receivedBody);
                Assert.Equal("mock-chat", body.RootElement.GetProperty("model").GetString());
                Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
            }

            await serverTask;
        }
        finally
        {
            listener.Stop();
            Directory.Delete(dir, recursive: true);
        }
    }
}
