namespace AIKnowledgeBase.Tests;

using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.Memory;
using AIKnowledgeBase.Infrastructure.Persistence;
using Xunit;

/// <summary>
/// 记忆召回回归测试：跨会话召回、相关性门槛、向量召回、语义记忆写入与去重、
/// 工具会话隔离、访问计数不被检索污染。
/// </summary>
public class MemoryRecallTests
{
    private static MemoryItem Item(MemoryKind kind, string content, double importance = 0.6,
        Guid? session = null, DateTimeOffset? created = null, string? knowledgeType = null,
        float[]? vector = null) => new()
    {
        Kind = kind, Content = content, Importance = importance, SessionId = session,
        CreatedAt = created ?? DateTimeOffset.Now, LastAccessedAt = created ?? DateTimeOffset.Now,
        KnowledgeType = knowledgeType, Vector = vector
    };

    /// <summary>按文本查表返回固定向量的 Embedding 替身，用于验证"语义相近但字面不同"的召回。</summary>
    private sealed class MapEmbedding : IEmbeddingProvider
    {
        private readonly Dictionary<string, float[]> _map;
        public MapEmbedding(Dictionary<string, float[]> map) => _map = map;

        public EmbeddingKind Kind => EmbeddingKind.Local;

        public Task<float[][]> EmbedAsync(IEnumerable<string> texts, CancellationToken ct)
            => Task.FromResult(texts.Select(t => _map.TryGetValue(t, out var v) ? v : new float[] { 0, 1 }).ToArray());
    }

    #region 会话隔离与跨会话召回

    /// <summary>会话 A 里记下的经历，在新会话 B 里必须还能召回（换会话不失忆）。</summary>
    [Fact]
    public async Task EpisodicMemory_IsRecalledAcrossSessions()
    {
        using var db = new AppDbContext(":memory:");
        var manager = new MemoryManager(new SqliteMemoryStore(db));
        var sessionA = Guid.NewGuid();
        var sessionB = Guid.NewGuid();

        await manager.AddAsync(Item(MemoryKind.Episodic, "用户上次问的是 Avalonia 的绑定写法", session: sessionA));

        var hits = await manager.RetrieveAsync(new MemoryQuery
        {
            Query = "Avalonia 绑定怎么写", Limit = 5, SessionId = sessionB
        });

        Assert.Contains(hits, h => h.Item.Content.Contains("Avalonia"));
    }

    /// <summary>工作记忆仍然按会话硬隔离，未指定会话时也不应捞出别的会话内容。</summary>
    [Fact]
    public async Task WorkingMemory_StaysIsolatedPerSession()
    {
        using var db = new AppDbContext(":memory:");
        var manager = new MemoryManager(new SqliteMemoryStore(db));
        var sessionA = Guid.NewGuid();
        var sessionB = Guid.NewGuid();

        await manager.AddAsync(Item(MemoryKind.Working, "会话一的临时结论：用 SQLite 存向量", session: sessionA));

        var otherSession = await manager.RetrieveAsync(new MemoryQuery
        {
            Query = "SQLite 向量", Limit = 5, SessionId = sessionB,
            Kinds = new[] { MemoryKind.Working }
        });
        var noSession = await manager.RetrieveAsync(new MemoryQuery
        {
            Query = "SQLite 向量", Limit = 5, Kinds = new[] { MemoryKind.Working }
        });
        var sameSession = await manager.RetrieveAsync(new MemoryQuery
        {
            Query = "SQLite 向量", Limit = 5, SessionId = sessionA,
            Kinds = new[] { MemoryKind.Working }
        });

        Assert.Empty(otherSession);
        Assert.Empty(noSession);
        Assert.Single(sameSession);
    }

    /// <summary>MemoryTool 的检索必须带上当前会话，否则工作记忆查不到、还会串到别的会话。</summary>
    [Fact]
    public async Task MemoryTool_SearchScopesWorkingMemoryToSession()
    {
        using var db = new AppDbContext(":memory:");
        var manager = new MemoryManager(new SqliteMemoryStore(db));
        var tool = new MemoryTool(manager);
        var sessionA = Guid.NewGuid();
        var sessionB = Guid.NewGuid();

        await manager.AddAsync(Item(MemoryKind.Working, "本会话刚定下的方案：用 RRF 融合", session: sessionA));

        var inSame = await tool.ExecuteAsync("search",
            "{\"query\":\"RRF 融合\",\"memoryType\":\"working\"}", sessionId: sessionA);
        var inOther = await tool.ExecuteAsync("search",
            "{\"query\":\"RRF 融合\",\"memoryType\":\"working\"}", sessionId: sessionB);

        Assert.Contains("本会话刚定下的方案", inSame);
        Assert.Contains("未找到", inOther);
    }

    #endregion

    #region 相关性门槛

    /// <summary>毫不相关的记忆不能被召回：情景记忆带近因加成，旧实现让它无限通过门槛。</summary>
    [Fact]
    public async Task UnrelatedMemory_IsNotRecalled()
    {
        using var db = new AppDbContext(":memory:");
        var manager = new MemoryManager(new SqliteMemoryStore(db));

        await manager.AddAsync(Item(MemoryKind.Episodic, "用户问：今天天气晴朗适合运动", importance: 0.9));

        var hits = await manager.RetrieveAsync(new MemoryQuery
        {
            Query = "C# 里 async void 有什么坑", Limit = 5, MinScore = 0.25
        });

        Assert.Empty(hits);
    }

    /// <summary>相关记忆仍要召回，门槛不能把正常命中一起砍掉。</summary>
    [Fact]
    public async Task RelatedMemory_IsStillRecalled()
    {
        using var db = new AppDbContext(":memory:");
        var manager = new MemoryManager(new SqliteMemoryStore(db));

        await manager.AddAsync(Item(MemoryKind.Episodic, "用户问：今天天气晴朗适合运动"));
        await manager.AddAsync(Item(MemoryKind.Episodic, "用户问：C# 的 async void 会吞异常"));

        var hits = await manager.RetrieveAsync(new MemoryQuery
        {
            Query = "C# 里 async void 有什么坑", Limit = 5, MinScore = 0.25
        });

        Assert.Contains(hits, h => h.Item.Content.Contains("async void"));
        Assert.DoesNotContain(hits, h => h.Item.Content.Contains("天气"));
    }

    #endregion

    #region 向量召回

    /// <summary>字面不重合但语义相近的记忆，应通过向量召回（旧实现向量列只写不读，永远召回不到）。</summary>
    [Fact]
    public async Task SemanticallySimilarMemory_IsRecalledByVector()
    {
        using var db = new AppDbContext(":memory:");
        var store = new SqliteMemoryStore(db);
        var memoryText = "用户喜欢暗色界面和低饱和配色";
        var queryText = "深色主题可以吗？";

        var embedding = new MapEmbedding(new Dictionary<string, float[]>
        {
            [memoryText] = new float[] { 1f, 0.05f },
            [queryText] = new float[] { 1f, 0f }
        });
        var manager = new MemoryManager(store, embedding: embedding);
        await manager.AddAsync(Item(MemoryKind.Semantic, memoryText, importance: 0.9,
            knowledgeType: MemoryExtractor.Preference));

        var hits = await manager.RetrieveAsync(new MemoryQuery
        {
            Query = queryText, Limit = 5, Kinds = new[] { MemoryKind.Semantic }, MinScore = 0.25
        });

        Assert.Single(hits);
        Assert.Equal(memoryText, hits[0].Item.Content);

        // 没有向量时只剩噪声级别的词法分，必须被门槛挡掉——证明召回确实来自向量
        var lexicalOnly = await new MemoryManager(store).RetrieveAsync(new MemoryQuery
        {
            Query = queryText, Limit = 5, Kinds = new[] { MemoryKind.Semantic }, MinScore = 0.25
        });
        Assert.Empty(lexicalOnly);
    }

    /// <summary>向量写入后必须能读回来，否则检索侧永远拿不到。</summary>
    [Fact]
    public async Task Store_RoundTripsVector()
    {
        using var db = new AppDbContext(":memory:");
        var store = new SqliteMemoryStore(db);
        var item = Item(MemoryKind.Semantic, "带向量的记忆", vector: new[] { 0.1f, 0.2f, 0.3f });

        await store.AddAsync(item);
        var loaded = await store.GetAsync(item.Id);

        Assert.NotNull(loaded);
        Assert.NotNull(loaded!.Vector);
        Assert.Equal(item.Vector!.Length, loaded.Vector!.Length);
        Assert.Equal(0.3f, loaded.Vector[2], 3);
    }

    #endregion

    #region 语义记忆写入

    /// <summary>同一事实重复出现时只保留一条，避免每轮对话都追加。</summary>
    [Fact]
    public async Task SemanticMemory_DeduplicatesByContent()
    {
        using var db = new AppDbContext(":memory:");
        var manager = new MemoryManager(new SqliteMemoryStore(db));

        var first = await manager.AddAsync(Item(MemoryKind.Semantic, "用户是 C# 开发者"));
        var second = await manager.AddAsync(Item(MemoryKind.Semantic, "用户是 C# 开发者"));

        Assert.Equal(first, second);
        var counts = await manager.GetCountsAsync();
        Assert.Equal(1, counts[MemoryKind.Semantic]);
    }

    [Fact]
    public void Extractor_PicksIdentityAndPreference()
    {
        var candidates = MemoryExtractor.Extract("我叫李雷，是一名后端工程师。我喜欢简洁的中文回答。");

        Assert.Contains(candidates, c => c.Content.Contains("李雷") && c.KnowledgeType == MemoryExtractor.Factual);
        Assert.Contains(candidates, c => c.Content.Contains("简洁") && c.KnowledgeType == MemoryExtractor.Preference);
    }

    [Fact]
    public void Extractor_IgnoresQuestionsAndTransientMood()
    {
        Assert.Empty(MemoryExtractor.Extract("你知道我喜欢什么吗？"));
        Assert.Empty(MemoryExtractor.Extract("我今天不太喜欢这个方案。"));
    }

    [Fact]
    public void Extractor_KeepsExplicitRememberRequest()
    {
        var candidates = MemoryExtractor.Extract("记住：回答里不要出现表格。");

        Assert.Single(candidates);
        Assert.Equal(0.9, candidates[0].Importance, 3);
    }

    /// <summary>"我叫…"不等于自我介绍，动词句不能被记成身份。</summary>
    [Fact]
    public void Extractor_DoesNotTreatVerbPhraseAsName()
    {
        var candidates = MemoryExtractor.Extract("我叫人去修电脑。");

        Assert.DoesNotContain(candidates, c => c.Content.Contains("修电脑"));
    }

    #endregion

    #region 访问计数 / TTL

    /// <summary>检索只应刷新真正返回的命中；旧实现把全部候选都 +1，重要度信号被污染且每轮 N 次写库。</summary>
    [Fact]
    public async Task Retrieval_TouchesOnlyReturnedHits()
    {
        using var db = new AppDbContext(":memory:");
        var store = new SqliteMemoryStore(db);
        var manager = new MemoryManager(store);
        var a = Item(MemoryKind.Semantic, "Avalonia 的样式选择器语法");
        var b = Item(MemoryKind.Semantic, "Avalonia 的数据绑定写法");
        var c = Item(MemoryKind.Semantic, "Avalonia 的主题切换实现");
        await manager.AddAsync(a);
        await manager.AddAsync(b);
        await manager.AddAsync(c);

        var hits = await manager.RetrieveAsync(new MemoryQuery
        {
            Query = "Avalonia 样式选择器", Limit = 1, Kinds = new[] { MemoryKind.Semantic }
        });

        Assert.Single(hits);
        var counts = (await store.ListAsync(MemoryKind.Semantic, ct: CancellationToken.None))
            .ToDictionary(i => i.Id, i => i.AccessCount);
        Assert.Equal(1, counts[hits[0].Item.Id]);
        Assert.Equal(1, counts.Values.Sum());
    }

    /// <summary>工作记忆 TTL 按最后访问时间续期：持续对话不该被固定时长整段清空。</summary>
    [Fact]
    public void WorkingMemory_TtlRenewsOnAccess()
    {
        var now = DateTimeOffset.Now;
        var wm = new WorkingMemory(new MemoryConfig { WorkingMemoryTtlMinutes = 60 });
        var touched = wm.Add(Item(MemoryKind.Working, "用户偏好简洁的中文回答", created: now));
        wm.Add(Item(MemoryKind.Working, "今天天气晴朗适合运动", created: now));

        var hits = wm.Retrieve(new MemoryQuery { Query = "简洁回答", Limit = 5 },
            now.AddMinutes(50));
        Assert.Single(hits);
        Assert.Equal(touched, hits[0].Item.Id);

        // 100 分钟后：刚被命中过的记忆因访问续期而保留，未被命中的已过期
        var expired = wm.ListExpired(now.AddMinutes(100));
        Assert.Single(expired);
        Assert.Contains("天气", expired[0].Content);
    }

    #endregion
}