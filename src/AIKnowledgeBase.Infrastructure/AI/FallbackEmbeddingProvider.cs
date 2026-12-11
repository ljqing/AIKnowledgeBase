namespace AIKnowledgeBase.Infrastructure.AI;

using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;

/// <summary>
/// 降级链中的一级：名字、类型、按需创建实例、探测超时。
/// 用工厂而不是实例，是为了「没轮到的来源完全不初始化」——
/// 内置模型不进内存、Ollama 不建连接、在线接口不读凭据。
/// </summary>
public sealed record EmbeddingCandidate(
    string Name,
    EmbeddingKind Kind,
    Func<IEmbeddingProvider> Factory,
    TimeSpan ProbeTimeout);

/// <summary>
/// 多级降级嵌入：按候选顺序探测，第一个真正能出向量的作为本次会话的来源，
/// 之后粘住不再重复探测（避免每次检索都去等一个挂掉的 Ollama 超时）。
/// 运行期该来源失效（服务被关、接口欠费）时自动切到下一级，并把切换原因写日志。
/// 关键约束：一次会话内只用一个来源，因为不同模型的向量维度不同，混用会让余弦相似度失真。
/// </summary>
public sealed class FallbackEmbeddingProvider : IEmbeddingProvider, IDisposable
{
    /// <summary>探测用的短文本：能出非零向量就说明这一级可用。</summary>
    private const string ProbeText = "嵌入连通性探测";

    private readonly IReadOnlyList<EmbeddingCandidate> _candidates;
    private readonly IAppLogger _log;
    private readonly SemaphoreSlim _switchGate = new(1, 1);
    private readonly List<IEmbeddingProvider> _created = new();
    private readonly Dictionary<string, IEmbeddingProvider> _byName = new();

    private IEmbeddingProvider? _active;
    private int _activeIndex = -1;
    private int _dimensions;

    public FallbackEmbeddingProvider(
        IReadOnlyList<EmbeddingCandidate> candidates,
        IAppLogger? logger = null)
    {
        if (candidates is null || candidates.Count == 0)
            throw new ArgumentException("at least one embedding candidate is required", nameof(candidates));

        _candidates = candidates;
        _log = logger ?? NullAppLogger.Instance;
    }

    /// <summary>当前生效的来源类型；尚未激活时返回首个候选的类型。</summary>
    public EmbeddingKind Kind => _active?.Kind ?? _candidates[0].Kind;

    /// <summary>当前生效的来源名（用于日志与界面），未激活时为空。</summary>
    public string ActiveName => _active is null ? "" : _candidates[_activeIndex].Name;

    /// <summary>当前向量维度；本次会话还没出过向量时为 0。</summary>
    public int Dimensions => _dimensions;

    /// <summary>降级链里所有候选的名称，按尝试顺序。</summary>
    public IReadOnlyList<string> CandidateNames => _candidates.Select(c => c.Name).ToList();

    public async Task<float[][]> EmbedAsync(IEnumerable<string> texts, CancellationToken ct)
    {
        var list = texts as IReadOnlyList<string> ?? texts.ToList();
        if (list.Count == 0) return Array.Empty<float[]>();

        var provider = await EnsureActiveAsync(ct).ConfigureAwait(false);

        try
        {
            var vectors = await provider.EmbedAsync(list, ct).ConfigureAwait(false);
            TrackDimensions(vectors);
            return vectors;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 运行期失效：切下一级重试同一批文本
            var replacement = await FailOverAsync(ex, ct).ConfigureAwait(false);
            var vectors = await replacement.EmbedAsync(list, ct).ConfigureAwait(false);
            TrackDimensions(vectors);
            return vectors;
        }
    }

    /// <summary>首次使用时按顺序探测，成功后固定为本次会话的来源。</summary>
    private async Task<IEmbeddingProvider> EnsureActiveAsync(CancellationToken ct)
    {
        if (_active is not null) return _active;

        await _switchGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_active is not null) return _active;

            for (var i = 0; i < _candidates.Count; i++)
            {
                var candidate = _candidates[i];
                IEmbeddingProvider provider;
                try
                {
                    provider = Create(candidate);
                    await ProbeAsync(candidate, provider, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _log.Warn("Embedding", Texts.Format(
                        "log.embedding.probeFailed", candidate.Name, Describe(ex)), ex);
                    continue;
                }

                Activate(i, provider);
                return provider;
            }

            throw new InvalidOperationException(Texts.Get("log.embedding.allUnavailable"));
        }
        finally
        {
            _switchGate.Release();
        }
    }

    /// <summary>当前来源失效：从它的下一级继续找，找到就切换并返回。</summary>
    private async Task<IEmbeddingProvider> FailOverAsync(Exception failure, CancellationToken ct)
    {
        await _switchGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var fromIndex = _activeIndex;
            var failedName = fromIndex >= 0 ? _candidates[fromIndex].Name : "";

            for (var i = fromIndex + 1; i < _candidates.Count; i++)
            {
                var candidate = _candidates[i];
                try
                {
                    var provider = Create(candidate);
                    await ProbeAsync(candidate, provider, ct).ConfigureAwait(false);
                    Activate(i, provider);
                    _log.Warn("Embedding", Texts.Format(
                        "log.embedding.fallbackActivated", failedName, Describe(failure), candidate.Name), failure);
                    return provider;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _log.Warn("Embedding", Texts.Format(
                        "log.embedding.probeFailed", candidate.Name, Describe(ex)), ex);
                }
            }

            // 后面没有可用的了：把原异常抛回上层，由检索逻辑降级到关键词
            throw new InvalidOperationException(
                Texts.Format("log.embedding.allUnavailable"), failure);
        }
        finally
        {
            _switchGate.Release();
        }
    }

    private IEmbeddingProvider Create(EmbeddingCandidate candidate)
    {
        // 同一个候选只创建一次：重复降级回来时不重复占用 Http 连接 / 模型内存
        if (_byName.TryGetValue(candidate.Name, out var existing)) return existing;

        var provider = candidate.Factory();
        _byName[candidate.Name] = provider;
        _created.Add(provider);
        return provider;
    }

    /// <summary>真正跑一次推理：配置文件写着可用、实际不可用（服务没起、端口拒连）都在这一步暴露。</summary>
    private static async Task ProbeAsync(
        EmbeddingCandidate candidate, IEmbeddingProvider provider, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(candidate.ProbeTimeout);

        var vectors = await provider.EmbedAsync(new[] { ProbeText }, timeout.Token).ConfigureAwait(false);
        if (vectors.Length == 0 || vectors[0].Length == 0)
            throw new InvalidOperationException(Texts.Get("log.embedding.probeEmpty"));
    }

    private void Activate(int index, IEmbeddingProvider provider)
    {
        _activeIndex = index;
        _active = provider;
        _log.Info("Embedding", Texts.Format("log.embedding.active", _candidates[index].Name));
    }

    /// <summary>记录维度；维度变了说明换了模型，旧向量不可再用，必须提示重建。</summary>
    private void TrackDimensions(IReadOnlyList<float[]> vectors)
    {
        var dim = vectors.FirstOrDefault(v => v is { Length: > 0 })?.Length ?? 0;
        if (dim == 0) return;

        if (_dimensions != 0 && _dimensions != dim)
        {
            _log.Warn("Embedding", Texts.Format(
                "log.embedding.dimensionChanged", _dimensions, dim, ActiveName));
        }

        _dimensions = dim;
    }

    private static string Describe(Exception ex)
    {
        var inner = ex.InnerException is null ? "" : " ← " + ex.InnerException.Message;
        var message = ex.Message + inner;
        return message.Length > 240 ? message[..240] + "…" : message;
    }

    public void Dispose()
    {
        foreach (var provider in _created)
        {
            if (provider is IDisposable disposable)
            {
                try { disposable.Dispose(); } catch { /* 释放失败不影响退出 */ }
            }
        }
        _created.Clear();
        _switchGate.Dispose();
    }
}