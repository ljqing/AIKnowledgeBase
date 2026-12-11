namespace AIKnowledgeBase.Infrastructure.Memory;

using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;

/// <summary>
/// 记忆管理器：统一调度四种记忆类型的增删查、整合与遗忘。
/// - 工作记忆写入内存；情景/语义/感知写入 SQLite。
/// - 长期记忆在写入时尽量生成向量，检索时用同一 Embedding 计算查询向量；
///   Embedding 不可用（本地未装模型 / 服务离线）时自动退回纯词法，不阻断对话。
/// - 检索跨类型汇总后按分数统一排序。
/// - 整合把高重要性记忆提升到更高层并打标记；遗忘支持三种策略。
/// </summary>
public sealed class MemoryManager : IMemoryManager
{
    private readonly MemoryConfig _config;
    private readonly WorkingMemory _working;
    private readonly SqliteMemoryStore _store;
    private readonly LongTermMemory _longTerm;
    private readonly IEmbeddingProvider? _embedding;

    public MemoryManager(SqliteMemoryStore store, MemoryConfig? config = null,
        IEmbeddingProvider? embedding = null)
    {
        _config = config ?? new MemoryConfig();
        _store = store;
        _working = new WorkingMemory(_config);
        _longTerm = new LongTermMemory(store, _config);
        _embedding = embedding;
    }

    /// <summary>供测试/诊断访问工作记忆内部。</summary>
    internal WorkingMemory Working => _working;

    public async Task<Guid> AddAsync(MemoryItem item, CancellationToken ct = default)
    {
        if (item.Kind == MemoryKind.Working)
        {
            _working.Add(item);
            return item.Id;
        }

        // 语义记忆是"用户的事实/偏好"，重复写入没有意义：命中同内容则只刷新访问时间
        if (item.Kind == MemoryKind.Semantic)
        {
            var existing = await _store.FindByContentAsync(item.Kind, item.Content, ct).ConfigureAwait(false);
            if (existing.HasValue)
            {
                await _store.TouchAsync(existing.Value, ct).ConfigureAwait(false);
                return existing.Value;
            }
        }

        var toStore = item.Vector is null ? item with { Vector = await TryEmbedAsync(item.Content, ct) }
                                          : item;
        return await _store.AddAsync(toStore, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<MemoryHit>> RetrieveAsync(MemoryQuery query, CancellationToken ct = default)
    {
        var results = new List<MemoryHit>();

        var wantsWorking = query.Kinds is null || query.Kinds.Count == 0 || query.Kinds.Contains(MemoryKind.Working);
        if (wantsWorking)
            results.AddRange(_working.Retrieve(query));

        // 查询向量只算一次，三类长期记忆共用
        var queryVector = await TryEmbedAsync(query.Query, ct).ConfigureAwait(false);

        foreach (var kind in new[] { MemoryKind.Episodic, MemoryKind.Semantic, MemoryKind.Perceptual })
        {
            if (query.Kinds is { Count: > 0 } && !query.Kinds.Contains(kind)) continue;
            results.AddRange(await _longTerm.RetrieveAsync(kind, query, queryVector, ct: ct).ConfigureAwait(false));
        }

        return results.OrderByDescending(h => h.Score).Take(query.Limit).ToList();
    }

    public async Task<int> ConsolidateAsync(
        MemoryKind from, MemoryKind to, double threshold, CancellationToken ct = default)
    {
        if (to <= from) return 0; // 只能向上提升：working→episodic→semantic

        var count = 0;
        if (from == MemoryKind.Working)
        {
            var candidates = _working.ListAll()
                .Where(i => i.Importance >= threshold && !i.ConsolidatedTo.HasValue)
                .ToList();
            foreach (var item in candidates)
            {
                var promoted = item with
                {
                    Id = Guid.NewGuid(),
                    Kind = to,
                    CreatedAt = DateTimeOffset.Now,
                    LastAccessedAt = DateTimeOffset.Now,
                    AccessCount = 0,
                    ConsolidatedTo = null,
                    Metadata = new Dictionary<string, string>(item.Metadata)
                };
                await AddAsync(promoted, ct).ConfigureAwait(false);
                _working.RemoveById(item.Id);
                count++;
            }
            return count;
        }

        // 长期记忆之间提升（episodic→semantic）：打标记避免重复，原记录保留
        var longTerm = await _store.ListAsync(from, ct: ct).ConfigureAwait(false);
        foreach (var item in longTerm.Where(i => i.Importance >= threshold && !i.ConsolidatedTo.HasValue))
        {
            var promoted = item with
            {
                Id = Guid.NewGuid(),
                Kind = to,
                CreatedAt = DateTimeOffset.Now,
                ConsolidatedTo = null,
                Metadata = new Dictionary<string, string>(item.Metadata)
            };
            await AddAsync(promoted, ct).ConfigureAwait(false);
            await _store.MarkConsolidatedAsync(item.Id, to, ct).ConfigureAwait(false);
            count++;
        }
        return count;
    }

    public async Task<int> ForgetAsync(ForgetStrategy strategy, double threshold = 0.1,
        int maxAgeDays = 30, int capacity = 1000, CancellationToken ct = default)
    {
        var removed = 0;
        var now = DateTimeOffset.Now;

        // 工作记忆
        if (strategy == ForgetStrategy.TimeBased)
            removed += _working.Remove(i => (now - i.CreatedAt).TotalDays > maxAgeDays).Count;
        else if (strategy == ForgetStrategy.ImportanceBased)
            removed += _working.Remove(i => i.Importance < threshold).Count;
        else if (strategy == ForgetStrategy.CapacityBased)
        {
            var all = _working.ListAll().OrderBy(i => i.Importance).ThenBy(i => i.CreatedAt).ToList();
            var excess = Math.Max(0, all.Count - capacity);
            foreach (var item in all.Take(excess)) { _working.RemoveById(item.Id); removed++; }
        }

        // 长期记忆
        switch (strategy)
        {
            case ForgetStrategy.ImportanceBased:
                removed += await _store.DeleteAsync(i => i.Importance < threshold, ct).ConfigureAwait(false);
                break;
            case ForgetStrategy.TimeBased:
                removed += await _store.DeleteAsync(i => (now - i.CreatedAt).TotalDays > maxAgeDays, ct).ConfigureAwait(false);
                break;
            case ForgetStrategy.CapacityBased:
                var all = await _store.ListAsync(null, ct: ct).ConfigureAwait(false);
                var victimIds = all.OrderBy(i => i.Importance).ThenBy(i => i.CreatedAt)
                    .Take(Math.Max(0, all.Count - capacity)).Select(i => i.Id).ToHashSet();
                removed += await _store.DeleteAsync(i => victimIds.Contains(i.Id), ct).ConfigureAwait(false);
                break;
        }
        return removed;
    }

    public Task ClearWorkingAsync(Guid? sessionId, CancellationToken ct = default)
    {
        if (sessionId.HasValue)
            _working.Remove(i => i.SessionId == sessionId);
        else
            _working.Clear();
        return Task.CompletedTask;
    }

    public async Task<IReadOnlyDictionary<MemoryKind, int>> GetCountsAsync(CancellationToken ct = default)
    {
        var stored = await _store.CountByKindAsync(ct).ConfigureAwait(false);
        var result = new Dictionary<MemoryKind, int> { [MemoryKind.Working] = _working.Count };
        foreach (var kind in new[] { MemoryKind.Episodic, MemoryKind.Semantic, MemoryKind.Perceptual })
            result[kind] = stored.TryGetValue(kind, out var n) ? n : 0;
        return result;
    }

    /// <summary>按时间倒序列出长期记忆，供设置页逐条查看与删除。</summary>
    public async Task<IReadOnlyList<MemoryItem>> ListAsync(MemoryKind? kind = null, int limit = 200,
        CancellationToken ct = default)
    {
        var items = await _store.ListAsync(kind, ct: ct).ConfigureAwait(false);
        return items.OrderByDescending(i => i.CreatedAt).Take(Math.Max(1, limit)).ToList();
    }

    public Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
        => _store.DeleteByIdAsync(id, ct);

    /// <summary>清空长期记忆（工作记忆本就在内存里，一并清掉）。</summary>
    public async Task<int> ClearAllAsync(CancellationToken ct = default)
    {
        var removed = await _store.DeleteByKindsAsync(
            new[] { MemoryKind.Episodic, MemoryKind.Semantic, MemoryKind.Perceptual }, ct).ConfigureAwait(false);
        _working.Clear();
        return removed;
    }

    /// <summary>
    /// 把历史情景记忆里的自我介绍/偏好回填成语义条目。
    /// 情景记忆的正文是"用户问：… / 回答摘要：…"，只取问题那一行喂给抽取器，
    /// 避免把助手的长回答也当成用户事实。
    /// </summary>
    public async Task<int> ExtractSemanticFromEpisodicAsync(CancellationToken ct = default)
    {
        var episodic = await _store.ListAsync(MemoryKind.Episodic, ct: ct).ConfigureAwait(false);
        var added = 0;
        foreach (var item in episodic)
        {
            var question = ExtractQuestionLine(item.Content);
            if (string.IsNullOrWhiteSpace(question)) continue;

            foreach (var candidate in MemoryExtractor.Extract(question))
            {
                var existing = await _store.FindByContentAsync(MemoryKind.Semantic, candidate.Content, ct)
                    .ConfigureAwait(false);
                if (existing.HasValue) continue; // 已有同内容事实，跳过

                await AddAsync(new MemoryItem
                {
                    Kind = MemoryKind.Semantic,
                    Content = candidate.Content,
                    Importance = candidate.Importance,
                    KnowledgeType = candidate.KnowledgeType,
                    SessionId = item.SessionId,
                    Metadata = new Dictionary<string, string> { ["source"] = "episodic-backfill" }
                }, ct).ConfigureAwait(false);
                added++;
            }
        }
        return added;
    }

    /// <summary>取情景记忆正文首行"用户问：…"里的问题部分；中英两种前缀都认。</summary>
    private static string ExtractQuestionLine(string content)
    {
        var firstLine = content.Replace("\r", "").Split('\n').FirstOrDefault()?.Trim() ?? "";
        foreach (var prefix in new[] { "用户问：", "用户问:", "User asked: ", "User asked：" })
            if (firstLine.StartsWith(prefix, StringComparison.Ordinal))
                return firstLine[prefix.Length..].Trim();
        return "";
    }

    /// <summary>生成向量；Embedding 不可用或返回异常时静默降级为 null（纯词法召回）。</summary>
    private async Task<float[]?> TryEmbedAsync(string text, CancellationToken ct)
    {
        if (_embedding is null || string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            var vectors = await _embedding.EmbedAsync(new[] { text }, ct).ConfigureAwait(false);
            return vectors.Length > 0 && vectors[0].Length > 0 ? vectors[0] : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null; // 本地模型未安装 / 服务离线：不影响记忆读写
        }
    }
}