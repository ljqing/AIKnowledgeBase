namespace AIKnowledgeBase.Tests;

using System.Net;
using System.Text;
using System.Text.Json;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using Xunit;

public class OllamaInferenceEngineTests
{
    /// <summary>模拟 Ollama /api/chat 的 NDJSON 流式响应。</summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly string _ndjson;
        private readonly HttpStatusCode _status;
        public HttpRequestMessage? CapturedRequest { get; private set; }
        public string? CapturedBody { get; private set; }

        public StubHandler(string ndjson, HttpStatusCode status = HttpStatusCode.OK)
        {
            _ndjson = ndjson;
            _status = status;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            CapturedRequest = request;
            if (request.Content is not null)
                CapturedBody = await request.Content.ReadAsStringAsync(ct);

            return new HttpResponseMessage(_status)
            {
                Content = new StringContent(_ndjson, Encoding.UTF8, "application/json")
            };
        }
    }

    private const string Ndjson =
        "{\"message\":{\"role\":\"assistant\",\"content\":\"你\"},\"done\":false}\n" +
        "{\"message\":{\"role\":\"assistant\",\"content\":\"好\"},\"done\":false}\n" +
        "{\"message\":{\"role\":\"assistant\",\"content\":\"\"},\"done\":true}\n";

    [Fact]
    public async Task GenerateAsync_ShouldStreamTokensAndSendSystemRole()
    {
        var handler = new StubHandler(Ndjson);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:11434/") };
        var client = new OllamaClient(http);
        var engine = new OllamaInferenceEngine(client, "qwen2.5:7b");

        var request = new ChatRequest
        {
            Question = "你是谁",
            History = new[] { new ChatMessage { Role = MessageRole.User, Content = "上一句" } },
            Context = new[]
            {
                new SearchResult
                {
                    Score = 0.8,
                    Chunk = new TextChunk
                    {
                        DocumentId = Guid.NewGuid(), KnowledgeBaseId = Guid.NewGuid(),
                        Content = "参考内容", DocumentName = "手册.pdf", SourceLocation = "第2页"
                    }
                }
            },
            SystemPrompt = "你是知识库助手"
        };

        var tokens = new List<string>();
        await foreach (var t in engine.GenerateAsync(request, CancellationToken.None))
            tokens.Add(t);

        Assert.Equal("你好", string.Concat(tokens));
        Assert.Equal(HttpMethod.Post, handler.CapturedRequest!.Method);
        Assert.Equal("http://localhost:11434/api/chat", handler.CapturedRequest.RequestUri!.ToString());

        using var body = JsonDocument.Parse(handler.CapturedBody!);
        Assert.Equal("qwen2.5:7b", body.RootElement.GetProperty("model").GetString());
        Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
        var messages = body.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Contains("你是知识库助手", messages[0].GetProperty("content").GetString()!);
        Assert.Contains("手册.pdf", messages[0].GetProperty("content").GetString()!);
        Assert.Equal("上一句", messages[1].GetProperty("content").GetString());
        Assert.Equal("你是谁", messages[2].GetProperty("content").GetString());
    }

    [Fact]
    public async Task GenerateAsync_WithoutModel_ShouldThrow()
    {
        using var http = new HttpClient(new StubHandler(Ndjson))
        {
            BaseAddress = new Uri("http://localhost:11434/")
        };
        var engine = new OllamaInferenceEngine(new OllamaClient(http), "");

        var request = new ChatRequest
        {
            Question = "hi", History = Array.Empty<ChatMessage>(), Context = Array.Empty<SearchResult>()
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in engine.GenerateAsync(request, CancellationToken.None)) { }
        });
        Assert.Contains("localModel", ex.Message);
    }

    [Fact]
    public async Task GenerateAsync_OnHttpError_ShouldThrow()
    {
        var handler = new StubHandler("", HttpStatusCode.InternalServerError);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:11434/") };
        var engine = new OllamaInferenceEngine(new OllamaClient(http), "qwen2.5:7b");

        var request = new ChatRequest
        {
            Question = "hi", History = Array.Empty<ChatMessage>(), Context = Array.Empty<SearchResult>()
        };

        var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await foreach (var _ in engine.GenerateAsync(request, CancellationToken.None)) { }
        });
        Assert.Contains("500", ex.Message);
    }
}
