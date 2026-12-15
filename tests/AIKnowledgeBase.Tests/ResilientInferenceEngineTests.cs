namespace AIKnowledgeBase.Tests;

using System.Net.Http;
using System.Runtime.CompilerServices;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using Xunit;

/// <summary>
/// 推理降级回归：主引擎连不上自动切备用；流式已输出后失败不重发，避免答案重复。
/// </summary>
public class ResilientInferenceEngineTests
{
    private static ChatRequest Request => new()
    {
        Question = "问题",
        History = Array.Empty<ChatMessage>(),
        Context = Array.Empty<SearchResult>()
    };

    private static async IAsyncEnumerable<string> Tokens(params string[] tokens)
    {
        foreach (var token in tokens)
        {
            await Task.Yield();
            yield return token;
        }
    }

    private static async IAsyncEnumerable<string> Fail(string message)
    {
        await Task.Yield();
        throw new HttpRequestException(message);
#pragma warning disable CS0162 // 仅为满足 async-iterator 必须含 yield 的语法要求
        yield break;
#pragma warning restore CS0162
    }

    private static async IAsyncEnumerable<string> PartialThenFail()
    {
        await Task.Yield();
        yield return "A";
        yield return "B";
        throw new HttpRequestException("流中断");
    }

    private static async IAsyncEnumerable<string> CancelThenToken([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        yield return "不该出现";
    }

    private static async Task<string> CollectAsync(IAsyncEnumerable<string> source)
    {
        var text = new System.Text.StringBuilder();
        await foreach (var token in source)
            text.Append(token);
        return text.ToString();
    }

    private sealed class ScriptedEngine : IInferenceEngine
    {
        private readonly Func<ChatRequest, CancellationToken, IAsyncEnumerable<string>> _script;

        public ScriptedEngine(EngineKind kind,
            Func<ChatRequest, CancellationToken, IAsyncEnumerable<string>> script)
        {
            Kind = kind;
            _script = script;
        }

        public EngineKind Kind { get; }
        public IAsyncEnumerable<string> GenerateAsync(ChatRequest request, CancellationToken ct)
            => _script(request, ct);
    }

    [Fact]
    public async Task PrimarySucceeds_NoFallback()
    {
        var primary = new ScriptedEngine(EngineKind.Local, (_, _) => Tokens("你", "好"));
        var fallback = new ScriptedEngine(EngineKind.Online, (_, _) => Tokens("备用"));
        var engine = new ResilientInferenceEngine(primary, fallback);

        var text = await CollectAsync(engine.GenerateAsync(Request, CancellationToken.None));

        Assert.Equal("你好", text);
        Assert.False(engine.DidFallBack);
        Assert.Null(engine.FallbackKind);
    }

    [Fact]
    public async Task PrimaryFailsBeforeFirstToken_FallsBack()
    {
        var primary = new ScriptedEngine(EngineKind.Local, (_, _) => Fail("连接被拒绝"));
        var fallback = new ScriptedEngine(EngineKind.Online, (_, _) => Tokens("备", "用", "答", "案"));
        EngineKind? notified = null;
        var engine = new ResilientInferenceEngine(primary, fallback, (kind, _) => notified = kind);

        var text = await CollectAsync(engine.GenerateAsync(Request, CancellationToken.None));

        Assert.Equal("备用答案", text);
        Assert.True(engine.DidFallBack);
        Assert.Equal(EngineKind.Online, engine.FallbackKind);
        Assert.Equal(EngineKind.Online, notified);
        Assert.Contains("连接被拒绝", engine.FallbackReason);
    }

    [Fact]
    public async Task PrimaryFailsMidStream_DoesNotRepeatOrFallback()
    {
        var primary = new ScriptedEngine(EngineKind.Local, (_, _) => PartialThenFail());
        var fallback = new ScriptedEngine(EngineKind.Online, (_, _) => Tokens("备用"));
        var engine = new ResilientInferenceEngine(primary, fallback);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await CollectAsync(engine.GenerateAsync(Request, CancellationToken.None)));

        Assert.Equal("流中断", ex.Message);
        Assert.False(engine.DidFallBack);
    }

    [Fact]
    public async Task EmptyPrimaryResponse_FallsBack()
    {
        var primary = new ScriptedEngine(EngineKind.Local, (_, _) => Tokens());
        var fallback = new ScriptedEngine(EngineKind.Online, (_, _) => Tokens("补", "答"));
        var engine = new ResilientInferenceEngine(primary, fallback);

        var text = await CollectAsync(engine.GenerateAsync(Request, CancellationToken.None));

        Assert.Equal("补答", text);
        Assert.True(engine.DidFallBack);
    }

    [Fact]
    public async Task NoFallbackConfigured_PrimaryErrorPropagates()
    {
        var primary = new ScriptedEngine(EngineKind.Local, (_, _) => Fail("本地挂了"));
        var engine = new ResilientInferenceEngine(primary);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await CollectAsync(engine.GenerateAsync(Request, CancellationToken.None)));

        Assert.Contains("本地挂了", ex.Message);
        Assert.False(engine.DidFallBack);
    }

    [Fact]
    public async Task UserCancellation_DoesNotTriggerFallback()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var primary = new ScriptedEngine(EngineKind.Local, (_, ct) => CancelThenToken(ct));
        var fallback = new ScriptedEngine(EngineKind.Online, (_, _) => Tokens("备用"));
        var engine = new ResilientInferenceEngine(primary, fallback);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await CollectAsync(engine.GenerateAsync(Request, cts.Token)));

        Assert.False(engine.DidFallBack);
    }

    // ---- 原生事件流（Function Calling） ----

    private static async IAsyncEnumerable<InferenceEvent> TextEvents(params string[] chunks)
    {
        foreach (var chunk in chunks)
        {
            await Task.Yield();
            yield return new InferenceTextDelta(chunk);
        }
    }

    private static async IAsyncEnumerable<InferenceEvent> ToolEvents()
    {
        await Task.Yield();
        yield return new InferenceTextDelta("查一下");
        yield return new InferenceToolCall(new ToolInvocation
        {
            Id = "call_1", Name = "time", ArgumentsJson = "{}"
        });
    }

    private static async IAsyncEnumerable<InferenceEvent> FallbackToolEvents()
    {
        await Task.Yield();
        yield return new InferenceTextDelta("备用");
        yield return new InferenceToolCall(new ToolInvocation
        {
            Id = "call_2", Name = "weather", ArgumentsJson = "{\"city\":\"北京\"}"
        });
    }

    private static async IAsyncEnumerable<InferenceEvent> ToolThenFailEvents()
    {
        await Task.Yield();
        yield return new InferenceToolCall(new ToolInvocation
        {
            Id = "call_1", Name = "time", ArgumentsJson = "{}"
        });
        throw new HttpRequestException("流中断");
    }

    private static async IAsyncEnumerable<InferenceEvent> FailEvents(string message)
    {
        await Task.Yield();
        throw new HttpRequestException(message);
#pragma warning disable CS0162 // 仅为满足 async-iterator 必须含 yield 的语法要求
        yield break;
#pragma warning restore CS0162
    }

    private sealed class EventScriptedEngine : IInferenceEngine
    {
        private readonly Func<ChatRequest, CancellationToken, IAsyncEnumerable<InferenceEvent>> _script;

        public EventScriptedEngine(EngineKind kind,
            Func<ChatRequest, CancellationToken, IAsyncEnumerable<InferenceEvent>> script)
        {
            Kind = kind;
            _script = script;
        }

        public EngineKind Kind { get; }

        public async IAsyncEnumerable<string> GenerateAsync(ChatRequest request,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var ev in GenerateEventsAsync(request, ct))
                if (ev is InferenceTextDelta delta)
                    yield return delta.Text;
        }

        public IAsyncEnumerable<InferenceEvent> GenerateEventsAsync(ChatRequest request, CancellationToken ct)
            => _script(request, ct);
    }

    [Fact]
    public async Task GenerateEvents_PrimaryFailsBeforeEvent_FallsBackWithToolCalls()
    {
        var primary = new EventScriptedEngine(EngineKind.Local, (_, _) => FailEvents("连接被拒绝"));
        var fallback = new EventScriptedEngine(EngineKind.Online, (_, _) => FallbackToolEvents());
        EngineKind? notified = null;
        var engine = new ResilientInferenceEngine(primary, fallback, (kind, _) => notified = kind);
        var events = new List<InferenceEvent>();

        await foreach (var ev in engine.GenerateEventsAsync(Request, CancellationToken.None))
            events.Add(ev);

        Assert.Equal("备用",
            string.Concat(events.OfType<InferenceTextDelta>().Select(e => e.Text)));
        var call = Assert.Single(events.OfType<InferenceToolCall>()).Call;
        Assert.Equal("weather", call.Name);
        Assert.Equal("{\"city\":\"北京\"}", call.ArgumentsJson);
        Assert.True(engine.DidFallBack);
        Assert.Equal(EngineKind.Online, engine.FallbackKind);
        Assert.Equal(EngineKind.Online, notified);
        Assert.Contains("连接被拒绝", engine.FallbackReason);
    }

    [Fact]
    public async Task GenerateEvents_PrimarySucceeds_PassesThroughToolCallsAndGenerateAsyncFiltersText()
    {
        var primary = new EventScriptedEngine(EngineKind.Local, (_, _) => ToolEvents());
        var fallback = new EventScriptedEngine(EngineKind.Online, (_, _) => TextEvents("备用"));
        var engine = new ResilientInferenceEngine(primary, fallback);
        var events = new List<InferenceEvent>();

        await foreach (var ev in engine.GenerateEventsAsync(Request, CancellationToken.None))
            events.Add(ev);

        Assert.Equal("查一下",
            string.Concat(events.OfType<InferenceTextDelta>().Select(e => e.Text)));
        Assert.Equal("time", Assert.Single(events.OfType<InferenceToolCall>()).Call.Name);
        Assert.False(engine.DidFallBack);

        var text = await CollectAsync(engine.GenerateAsync(Request, CancellationToken.None));
        Assert.Equal("查一下", text);
        Assert.False(engine.DidFallBack);
    }

    [Fact]
    public async Task GenerateEvents_MidStreamFailureAfterToolCall_DoesNotFallback()
    {
        var primary = new EventScriptedEngine(EngineKind.Local, (_, _) => ToolThenFailEvents());
        var fallback = new EventScriptedEngine(EngineKind.Online, (_, _) => TextEvents("备用"));
        var engine = new ResilientInferenceEngine(primary, fallback);
        var received = new List<InferenceEvent>();

        var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await foreach (var ev in engine.GenerateEventsAsync(Request, CancellationToken.None))
                received.Add(ev);
        });

        Assert.Equal("流中断", ex.Message);
        Assert.Single(received.OfType<InferenceToolCall>());
        Assert.False(engine.DidFallBack);
    }
}
