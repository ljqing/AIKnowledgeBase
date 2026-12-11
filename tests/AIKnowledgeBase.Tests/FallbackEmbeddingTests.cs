namespace AIKnowledgeBase.Tests;

using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Persistence;
using Xunit;

/// <summary>多级降级嵌入：候选顺序、粘住、运行期失效切换、全部不可用时的表现。</summary>
public class FallbackEmbeddingTests
{
    [Fact]
    public async Task FirstUsableCandidateWins_AndStaysSticky()
    {
        var broken = new CountingProvider(EmbeddingKind.Local, vector: null);
        var working = new CountingProvider(EmbeddingKind.Onnx, vector: new[] { 1f, 0f, 0f });

        using var chain = new FallbackEmbeddingProvider(new[]
        {
            new EmbeddingCandidate("本地 Ollama", EmbeddingKind.Local, () => broken, TimeSpan.FromSeconds(1)),
            new EmbeddingCandidate("内置模型", EmbeddingKind.Onnx, () => working, TimeSpan.FromSeconds(1))
        });

        var vectors = await chain.EmbedAsync(new[] { "第一句" }, CancellationToken.None);

        Assert.Equal(1, vectors[0][0]);
        Assert.Equal(EmbeddingKind.Onnx, chain.Kind);
        Assert.Equal("内置模型", chain.ActiveName);
        Assert.Equal(1, broken.Calls);      // 探测失败一次
        Assert.Equal(2, working.Calls);     // 探测一次 + 正式一次

        await chain.EmbedAsync(new[] { "第二句" }, CancellationToken.None);
        await chain.EmbedAsync(new[] { "第三句" }, CancellationToken.None);

        Assert.Equal(1, broken.Calls);      // 粘住后不再回头试坏的那级
        Assert.Equal(4, working.Calls);
    }

    [Fact]
    public async Task ActiveProviderFailsLater_SwitchesToNextAndStillReturnsVectors()
    {
        var flaky = new CountingProvider(EmbeddingKind.Local, vector: new[] { 1f, 0f }, failAfter: 2);
        var backup = new CountingProvider(EmbeddingKind.Online, vector: new[] { 0f, 1f, 0f });

        using var chain = new FallbackEmbeddingProvider(new[]
        {
            new EmbeddingCandidate("本地 Ollama", EmbeddingKind.Local, () => flaky, TimeSpan.FromSeconds(1)),
            new EmbeddingCandidate("在线接口", EmbeddingKind.Online, () => backup, TimeSpan.FromSeconds(1))
        });

        // 第一次成功（探测时已经消耗掉一次成功调用，这里再调一次）
        await chain.EmbedAsync(new[] { "先探一次" }, CancellationToken.None);
        Assert.Equal(EmbeddingKind.Local, chain.Kind);

        // 第二次开始本地坏掉 → 自动切在线，调用方仍拿到向量，不抛异常
        var vectors = await chain.EmbedAsync(new[] { "本地挂了" }, CancellationToken.None);

        Assert.Equal(3, vectors[0].Length);
        Assert.Equal(EmbeddingKind.Online, chain.Kind);
        Assert.Equal("在线接口", chain.ActiveName);
        Assert.Equal(2, backup.Calls);      // 探测一次 + 接手重试一次
    }

    [Fact]
    public async Task AllCandidatesUnavailable_Throws()
    {
        using var chain = new FallbackEmbeddingProvider(new[]
        {
            new EmbeddingCandidate("本地 Ollama", EmbeddingKind.Local,
                () => new CountingProvider(EmbeddingKind.Local, vector: null), TimeSpan.FromSeconds(1)),
            new EmbeddingCandidate("在线接口", EmbeddingKind.Online,
                () => new CountingProvider(EmbeddingKind.Online, vector: null), TimeSpan.FromSeconds(1))
        });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => chain.EmbedAsync(new[] { "随便问问" }, CancellationToken.None));
    }

    [Fact]
    public async Task ProbeTimeout_FallsThroughToNextCandidate()
    {
        var slow = new CountingProvider(EmbeddingKind.Local, vector: new[] { 1f }, delayMs: 3000);
        var fast = new CountingProvider(EmbeddingKind.Onnx, vector: new[] { 0.5f, 0.5f });

        using var chain = new FallbackEmbeddingProvider(new[]
        {
            new EmbeddingCandidate("本地 Ollama", EmbeddingKind.Local, () => slow, TimeSpan.FromMilliseconds(80)),
            new EmbeddingCandidate("内置模型", EmbeddingKind.Onnx, () => fast, TimeSpan.FromSeconds(1))
        });

        var started = Environment.TickCount64;
        var vectors = await chain.EmbedAsync(new[] { "超时降级" }, CancellationToken.None);
        var elapsed = Environment.TickCount64 - started;

        Assert.Equal(2, vectors[0].Length);
        Assert.Equal("内置模型", chain.ActiveName);
        Assert.True(elapsed < 2500, $"探测应在超时后立即降级，实际耗时 {elapsed}ms");
    }

    [Fact]
    public async Task Dimensions_ReportedFromActualOutput()
    {
        using var chain = new FallbackEmbeddingProvider(new[]
        {
            new EmbeddingCandidate("内置模型", EmbeddingKind.Onnx,
                () => new CountingProvider(EmbeddingKind.Onnx, vector: new float[512]), TimeSpan.FromSeconds(1))
        });

        Assert.Equal(0, chain.Dimensions);
        await chain.EmbedAsync(new[] { "维度" }, CancellationToken.None);
        Assert.Equal(512, chain.Dimensions);
    }

    /// <summary>可控替身：vector 为 null 时模拟服务不可用，failAfter 次成功后开始失败，delayMs 模拟慢响应。</summary>
    private sealed class CountingProvider : IEmbeddingProvider
    {
        private readonly float[]? _vector;
        private readonly int _failAfter;
        private readonly int _delayMs;
        private int _calls;

        public CountingProvider(EmbeddingKind kind, float[]? vector, int failAfter = int.MaxValue, int delayMs = 0)
        {
            Kind = kind;
            _vector = vector;
            _failAfter = failAfter;
            _delayMs = delayMs;
        }

        public EmbeddingKind Kind { get; }

        public int Calls => _calls;

        public async Task<float[][]> EmbedAsync(IEnumerable<string> texts, CancellationToken ct)
        {
            _calls++;
            if (_delayMs > 0)
                await Task.Delay(_delayMs, ct).ConfigureAwait(false);

            if (_vector is null || _calls > _failAfter)
                throw new InvalidOperationException("服务不可用（模拟）");

            return texts.Select(_ => (float[])_vector.Clone()).ToArray();
        }
    }
}