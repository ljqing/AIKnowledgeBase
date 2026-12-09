namespace AIKnowledgeBase.Tests;

using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.Memory;
using AIKnowledgeBase.Infrastructure.Persistence;
using Xunit;

/// <summary>分层记忆系统回归测试：工作记忆 TTL/容量、长期记忆评分、整合与遗忘。</summary>
public class MemorySystemTests
{
    private static MemoryItem Item(MemoryKind kind, string content, double importance = 0.5,
        Guid? session = null, DateTimeOffset? created = null, string? knowledgeType = null) => new()
    {
        Kind = kind, Content = content, Importance = importance, SessionId = session,
        CreatedAt = created ?? DateTimeOffset.Now, LastAccessedAt = created ?? DateTimeOffset.Now,
        KnowledgeType = knowledgeType
    };

    #region 工作记忆

    [Fact]
    public void WorkingMemory_RetrievesByLexicalScore()
    {
        var wm = new WorkingMemory(new MemoryConfig { WorkingMemoryCapacity = 10 });
        wm.Add(Item(MemoryKind.Working, "用户偏好简洁的中文回答"));
        wm.Add(Item(MemoryKind.Working, "今天天气晴朗适合运动"));

        var hits = wm.Retrieve(new MemoryQuery { Query = "简洁回答", Limit = 5 });
        Assert.NotEmpty(hits);
        Assert.Contains("简洁", hits[0].Item.Content);
    }

    [Fact]
    public void WorkingMemory_EnforcesCapacityByLowImportance()
    {
        var wm = new WorkingMemory(new MemoryConfig { WorkingMemoryCapacity = 2 });
        wm.Add(Item(MemoryKind.Working, "低重要", 0.1));
        wm.Add(Item(MemoryKind.Working, "中重要", 0.5));
        wm.Add(Item(MemoryKind.Working, "高重要", 0.9));

        Assert.Equal(2, wm.Count);
        Assert.DoesNotContain(wm.ListAll(), i => i.Content == "低重要");
        Assert.Contains(wm.ListAll(), i => i.Content == "高重要");
    }

    [Fact]
    public void WorkingMemory_ExpiresByTtl()
    {
        var now = DateTimeOffset.Now;
        var wm = new WorkingMemory(new MemoryConfig { WorkingMemoryTtlMinutes = 60 });
        wm.Add(Item(MemoryKind.Working, "一条记忆", 0.5, created: now));

        // TTL 边界：60 分钟内未过期，超过后过期
        Assert.Empty(wm.ListExpired(now.AddMinutes(59)));
        Assert.Single(wm.ListExpired(now.AddMinutes(61)));
    }

    [Fact]
    public void WorkingMemory_SessionIsolation()
    {
        var wm = new WorkingMemory();
        var s1 = Guid.NewGuid();
        var s2 = Guid.NewGuid();
        wm.Add(Item(MemoryKind.Working, "会话一的秘密", session: s1));
        wm.Add(Item(MemoryKind.Working, "会话二的秘密", session: s2));

        var hits = wm.Retrieve(new MemoryQuery { Query = "秘密", SessionId = s1, Limit = 5 });
        Assert.All(hits, h => Assert.Equal(s1, h.Item.SessionId));
    }

    #endregion

    #region 长期记忆 / MemoryManager

    [Fact]
    public async Task LongTermMemory_EpisodicScoringIncludesRecency()
    {
        using var db = new AppDbContext(":memory:");
        var manager = new MemoryManager(new SqliteMemoryStore(db));
        var recent = Item(MemoryKind.Episodic, "人工智能项目进展", 0.8, created: DateTimeOffset.Now);
        var old = Item(MemoryKind.Episodic, "人工智能项目旧记录", 0.8, created: DateTimeOffset.Now.AddDays(-30));
        await manager.AddAsync(recent);
        await manager.AddAsync(old);

        var hits = await manager.RetrieveAsync(new MemoryQuery { Query = "人工智能", Limit = 5 });
        Assert.NotEmpty(hits);
        Assert.True(hits[0].Score > 0);
        // 同等重要性与相关性下，近因性高的得分更高
        var recentHit = hits.First(h => h.Item.Id == recent.Id);
        var oldHit = hits.First(h => h.Item.Id == old.Id);
        Assert.True(recentHit.Score > oldHit.Score);
    }

    [Fact]
    public async Task LongTermMemory_SemanticFilteredByKnowledgeType()
    {
        using var db = new AppDbContext(":memory:");
        var manager = new MemoryManager(new SqliteMemoryStore(db));
        await manager.AddAsync(Item(MemoryKind.Semantic, "用户偏好深色主题", 0.9, knowledgeType: "preference"));
        await manager.AddAsync(Item(MemoryKind.Semantic, "C# 是静态类型语言", 0.9, knowledgeType: "factual"));

        var hits = await manager.RetrieveAsync(new MemoryQuery
        {
            Query = "主题", Limit = 5,
            Kinds = new[] { MemoryKind.Semantic }, KnowledgeType = "preference"
        });
        Assert.Single(hits);
        Assert.Contains("深色主题", hits[0].Item.Content);
    }

    [Fact]
    public async Task Consolidate_PromotesWorkingToEpisodic()
    {
        using var db = new AppDbContext(":memory:");
        var manager = new MemoryManager(new SqliteMemoryStore(db));
        await manager.AddAsync(Item(MemoryKind.Working, "重要的项目决策", 0.9));
        await manager.AddAsync(Item(MemoryKind.Working, "随口一提的小事", 0.2));

        var count = await manager.ConsolidateAsync(MemoryKind.Working, MemoryKind.Episodic, 0.7);
        Assert.Equal(1, count);

        var episodic = await manager.RetrieveAsync(new MemoryQuery
        {
            Query = "项目决策", Limit = 5, Kinds = new[] { MemoryKind.Episodic }
        });
        Assert.Single(episodic);
    }

    [Fact]
    public async Task Forget_ImportanceBasedRemovesLowValueMemories()
    {
        using var db = new AppDbContext(":memory:");
        var manager = new MemoryManager(new SqliteMemoryStore(db));
        await manager.AddAsync(Item(MemoryKind.Semantic, "低价值记忆", 0.05));
        await manager.AddAsync(Item(MemoryKind.Semantic, "高价值记忆", 0.9));

        var removed = await manager.ForgetAsync(ForgetStrategy.ImportanceBased, threshold: 0.1);
        Assert.True(removed >= 1);
        var remaining = await manager.GetCountsAsync();
        Assert.Equal(1, remaining[MemoryKind.Semantic]);
    }

    [Fact]
    public async Task MemoryTool_SearchAndAdd()
    {
        using var db = new AppDbContext(":memory:");
        var manager = new MemoryManager(new SqliteMemoryStore(db));
        var tool = new MemoryTool(manager);

        var addResult = await tool.ExecuteAsync("add",
            "{\"content\":\"用户叫张三，是Python开发者\",\"memoryType\":\"semantic\",\"importance\":0.9}");
        Assert.Contains("已添加", addResult);

        var searchResult = await tool.ExecuteAsync("search",
            "{\"query\":\"张三\",\"memoryType\":\"semantic\"}");
        Assert.Contains("张三", searchResult);
    }

    [Fact]
    public async Task MemoryCounts_ReflectAllKinds()
    {
        using var db = new AppDbContext(":memory:");
        var manager = new MemoryManager(new SqliteMemoryStore(db));
        await manager.AddAsync(Item(MemoryKind.Working, "w"));
        await manager.AddAsync(Item(MemoryKind.Episodic, "e"));
        await manager.AddAsync(Item(MemoryKind.Semantic, "s"));
        await manager.AddAsync(Item(MemoryKind.Perceptual, "p", knowledgeType: null));

        var counts = await manager.GetCountsAsync();
        Assert.Equal(1, counts[MemoryKind.Working]);
        Assert.Equal(1, counts[MemoryKind.Episodic]);
        Assert.Equal(1, counts[MemoryKind.Semantic]);
        Assert.Equal(1, counts[MemoryKind.Perceptual]);
    }

    #endregion
}
