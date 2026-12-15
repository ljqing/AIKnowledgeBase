namespace AIKnowledgeBase.Tests;

using System.Net;
using System.Text;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Persistence;
using AIKnowledgeBase.Infrastructure.Security;
using Xunit;

public class OnlineInferenceEngineTests
{
    /// <summary>模拟 OpenAI 兼容 /chat/completions 的 SSE 流式响应。</summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly string _sse;
        private readonly HttpStatusCode _status;
        private readonly string _errorBody;
        public HttpRequestMessage? CapturedRequest { get; private set; }
        public string? CapturedBody { get; private set; }

        public StubHandler(string sse, HttpStatusCode status = HttpStatusCode.OK, string errorBody = "")
        {
            _sse = sse;
            _status = status;
            _errorBody = errorBody;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            CapturedRequest = request;
            if (request.Content is not null)
                CapturedBody = await request.Content.ReadAsStringAsync(ct);

            var content = _status == HttpStatusCode.OK ? _sse : _errorBody;
            return new HttpResponseMessage(_status)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json")
            };
        }
    }

    private const string Sse =
        "data: {\"choices\":[{\"delta\":{\"content\":\"你好\"}}]}\n" +
        "data: {\"choices\":[{\"delta\":{\"content\":\"，世界\"}}]}\n" +
        "data: {\"choices\":[{\"delta\":{}}]}\n" +
        "data: [DONE]\n";

    private static (OnlineApiService api, string dir) CreateApiWithDefaultConfig()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aikb-infer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var db = new AppDbContext(":memory:");
        var api = new OnlineApiService(new SqliteProviderConfigStore(db), new CredentialStore(dir));
        return (api, dir);
    }

    [Fact]
    public async Task GenerateAsync_ShouldStreamTokensAndSendCorrectRequest()
    {
        var (api, dir) = CreateApiWithDefaultConfig();
        try
        {
            await api.SaveAsync(new ProviderConfig
            {
                ProviderType = "OpenAI", DisplayName = "DeepSeek",
                BaseUrl = "https://api.deepseek.com/v1", DefaultModel = "deepseek-chat", IsDefault = true
            }, "sk-test-key", CancellationToken.None);

            var handler = new StubHandler(Sse);
            using var http = new HttpClient(handler);
            var engine = new OnlineInferenceEngine(api, http);

            var request = new ChatRequest
            {
                Question = "讲个笑话",
                History = Array.Empty<ChatMessage>(),
                Context = Array.Empty<SearchResult>()
            };

            var tokens = new List<string>();
            await foreach (var t in engine.GenerateAsync(request, CancellationToken.None))
                tokens.Add(t);

            Assert.Equal("你好，世界", string.Concat(tokens));
            Assert.Equal(HttpMethod.Post, handler.CapturedRequest!.Method);
            Assert.Equal("https://api.deepseek.com/v1/chat/completions",
                handler.CapturedRequest.RequestUri!.ToString());
            Assert.Equal("Bearer", handler.CapturedRequest.Headers.Authorization!.Scheme);
            Assert.Equal("sk-test-key", handler.CapturedRequest.Headers.Authorization.Parameter);
            Assert.Contains("\"model\":\"deepseek-chat\"", handler.CapturedBody!);
            Assert.Contains("\"stream\":true", handler.CapturedBody!);
            using (var doc = System.Text.Json.JsonDocument.Parse(handler.CapturedBody!))
            {
                var messages = doc.RootElement.GetProperty("messages").EnumerateArray().ToArray();
                Assert.Equal("讲个笑话", messages[^1].GetProperty("content").GetString());
                Assert.Equal("user", messages[^1].GetProperty("role").GetString());
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task GenerateAsync_ShouldInjectContextIntoSystemPrompt()
    {
        var (api, dir) = CreateApiWithDefaultConfig();
        try
        {
            await api.SaveAsync(new ProviderConfig
            {
                ProviderType = "OpenAI", DisplayName = "Test",
                BaseUrl = "https://api.test.com/v1", DefaultModel = "m", IsDefault = true
            }, null, CancellationToken.None);

            var handler = new StubHandler(Sse);
            using var http = new HttpClient(handler);
            var engine = new OnlineInferenceEngine(api, http);

            var request = new ChatRequest
            {
                Question = "内容是什么",
                History = new[] { new ChatMessage { Role = MessageRole.User, Content = "上一句" } },
                Context = new[]
                {
                    new SearchResult
                    {
                        Score = 0.9,
                        Chunk = new TextChunk
                        {
                            DocumentId = Guid.NewGuid(), KnowledgeBaseId = Guid.NewGuid(),
                            Content = "参考片段内容", DocumentName = "手册.pdf", SourceLocation = "第3页"
                        }
                    }
                },
                SystemPrompt = "你是助手"
            };

            await foreach (var _ in engine.GenerateAsync(request, CancellationToken.None)) { }

            Assert.Contains("你是助手", handler.CapturedBody!);
            Assert.Contains("手册.pdf", handler.CapturedBody!);
            Assert.Contains("第3页", handler.CapturedBody!);
            Assert.Contains("参考片段内容", handler.CapturedBody!);
            Assert.Contains("上一句", handler.CapturedBody!);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task GenerateAsync_WithoutConfig_ShouldThrowMeaningfulError()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aikb-infer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var db = new AppDbContext(":memory:");
            var api = new OnlineApiService(new SqliteProviderConfigStore(db), new CredentialStore(dir));
            var engine = new OnlineInferenceEngine(api, new HttpClient());

            var request = new ChatRequest
            {
                Question = "hi", History = Array.Empty<ChatMessage>(), Context = Array.Empty<SearchResult>()
            };

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await foreach (var _ in engine.GenerateAsync(request, CancellationToken.None)) { }
            });
            Assert.Contains("设置", ex.Message);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task GenerateAsync_OnHttpError_ShouldParseErrorMessage()
    {
        var (api, dir) = CreateApiWithDefaultConfig();
        try
        {
            await api.SaveAsync(new ProviderConfig
            {
                ProviderType = "OpenAI", DisplayName = "Test",
                BaseUrl = "https://api.test.com/v1", DefaultModel = "m", IsDefault = true
            }, null, CancellationToken.None);

            var handler = new StubHandler("", HttpStatusCode.Unauthorized,
                "{\"error\":{\"message\":\"Invalid API key\"}}");
            using var http = new HttpClient(handler);
            var engine = new OnlineInferenceEngine(api, http);

            var request = new ChatRequest
            {
                Question = "hi", History = Array.Empty<ChatMessage>(), Context = Array.Empty<SearchResult>()
            };

            var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
            {
                await foreach (var _ in engine.GenerateAsync(request, CancellationToken.None)) { }
            });
            Assert.Contains("401", ex.Message);
            Assert.Contains("Invalid API key", ex.Message);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task GenerateEventsAsync_ShouldParseFragmentedToolCallsAndSendTools()
    {
        var (api, dir) = CreateApiWithDefaultConfig();
        try
        {
            await api.SaveAsync(new ProviderConfig
            {
                ProviderType = "OpenAI", DisplayName = "Test",
                BaseUrl = "https://api.test.com/v1", DefaultModel = "m", IsDefault = true
            }, null, CancellationToken.None);

            var sse =
                "data: {\"choices\":[{\"delta\":{\"content\":\"查一下\"}}]}\n" +
                "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_abc\",\"type\":\"function\",\"function\":{\"name\":\"weather\",\"arguments\":\"{\\\"ci\"}}]}}]}\n" +
                "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"ty\\\":\\\"北京\\\"}\"}}]}}]}\n" +
                "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":1,\"id\":\"call_def\",\"type\":\"function\",\"function\":{\"name\":\"time\",\"arguments\":\"{\\\"timezone\\\":\\\"UTC\\\"}\"}}]}}]}\n" +
                "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n" +
                "data: [DONE]\n";

            var handler = new StubHandler(sse);
            using var http = new HttpClient(handler);
            var engine = new OnlineInferenceEngine(api, http);
            var request = new ChatRequest
            {
                Question = "北京天气和当前 UTC 时间",
                History = Array.Empty<ChatMessage>(),
                Context = Array.Empty<SearchResult>(),
                Tools = new[]
                {
                    new ToolDefinition
                    {
                        Name = "weather",
                        Description = "查天气",
                        ParametersJson = "{\"type\":\"object\",\"properties\":{\"city\":{\"type\":\"string\"}},\"required\":[\"city\"]}"
                    }
                },
                ToolChoice = "auto"
            };

            var events = new List<InferenceEvent>();
            await foreach (var ev in engine.GenerateEventsAsync(request, CancellationToken.None))
                events.Add(ev);

            Assert.Equal("查一下",
                string.Concat(events.OfType<InferenceTextDelta>().Select(e => e.Text)));
            var calls = events.OfType<InferenceToolCall>().Select(e => e.Call).ToList();
            Assert.Equal(2, calls.Count);
            Assert.Equal("call_abc", calls[0].Id);
            Assert.Equal("weather", calls[0].Name);
            Assert.Equal("{\"city\":\"北京\"}", calls[0].ArgumentsJson);
            Assert.Equal("call_def", calls[1].Id);
            Assert.Equal("time", calls[1].Name);
            Assert.Equal("{\"timezone\":\"UTC\"}", calls[1].ArgumentsJson);

            using var doc = System.Text.Json.JsonDocument.Parse(handler.CapturedBody!);
            var root = doc.RootElement;
            Assert.Equal("auto", root.GetProperty("tool_choice").GetString());
            var tool = root.GetProperty("tools")[0];
            Assert.Equal("function", tool.GetProperty("type").GetString());
            Assert.Equal("weather", tool.GetProperty("function").GetProperty("name").GetString());
            Assert.Equal("查天气", tool.GetProperty("function").GetProperty("description").GetString());
            var parameters = tool.GetProperty("function").GetProperty("parameters");
            Assert.Equal("object", parameters.GetProperty("type").GetString());
            Assert.Equal("string", parameters.GetProperty("properties").GetProperty("city").GetProperty("type").GetString());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task GenerateEventsAsync_ShouldSerializeToolHistoryAndSkipEmptyQuestion()
    {
        var (api, dir) = CreateApiWithDefaultConfig();
        try
        {
            await api.SaveAsync(new ProviderConfig
            {
                ProviderType = "OpenAI", DisplayName = "Test",
                BaseUrl = "https://api.test.com/v1", DefaultModel = "m", IsDefault = true
            }, null, CancellationToken.None);

            var handler = new StubHandler(
                "data: {\"choices\":[{\"delta\":{\"content\":\"完成\"}}]}\n" +
                "data: [DONE]\n");
            using var http = new HttpClient(handler);
            var engine = new OnlineInferenceEngine(api, http);
            var request = new ChatRequest
            {
                Question = "",
                History = new[]
                {
                    new ChatMessage { Role = MessageRole.User, Content = "北京天气？" },
                    new ChatMessage
                    {
                        Role = MessageRole.Assistant,
                        Content = "",
                        ToolCalls = new[]
                        {
                            new ToolInvocation { Id = "call_1", Name = "weather", ArgumentsJson = "{\"city\":\"北京\"}" }
                        }
                    },
                    new ChatMessage
                    {
                        Role = MessageRole.Tool,
                        Content = "晴 26°C",
                        ToolCallId = "call_1",
                        ToolName = "weather"
                    }
                },
                Context = Array.Empty<SearchResult>()
            };

            var text = "";
            await foreach (var ev in engine.GenerateEventsAsync(request, CancellationToken.None))
                if (ev is InferenceTextDelta delta) text += delta.Text;

            Assert.Equal("完成", text);
            using var doc = System.Text.Json.JsonDocument.Parse(handler.CapturedBody!);
            Assert.False(doc.RootElement.TryGetProperty("tools", out _));
            var messages = doc.RootElement.GetProperty("messages").EnumerateArray().ToArray();
            Assert.Equal(3, messages.Length);
            Assert.Equal("user", messages[0].GetProperty("role").GetString());

            var assistant = messages[1];
            Assert.Equal("assistant", assistant.GetProperty("role").GetString());
            var call = assistant.GetProperty("tool_calls")[0];
            Assert.Equal("call_1", call.GetProperty("id").GetString());
            Assert.Equal("function", call.GetProperty("type").GetString());
            Assert.Equal("weather", call.GetProperty("function").GetProperty("name").GetString());
            Assert.Equal("{\"city\":\"北京\"}", call.GetProperty("function").GetProperty("arguments").GetString());

            Assert.Equal("tool", messages[2].GetProperty("role").GetString());
            Assert.Equal("call_1", messages[2].GetProperty("tool_call_id").GetString());
            Assert.Equal("晴 26°C", messages[2].GetProperty("content").GetString());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
