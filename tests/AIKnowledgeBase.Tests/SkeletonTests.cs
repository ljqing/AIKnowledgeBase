namespace AIKnowledgeBase.Tests;

using AIKnowledgeBase.Core.Models;
using Xunit;

public class SkeletonTests
{
    [Fact]
    public void KnowledgeBase_ShouldInitializeWithId()
    {
        var kb = new KnowledgeBase { Name = "测试知识库" };

        Assert.NotEqual(Guid.Empty, kb.Id);
        Assert.Equal("测试知识库", kb.Name);
    }

    [Fact]
    public void ChunkOptions_ShouldUseDesignDefaults()
    {
        var options = new ChunkOptions();

        Assert.Equal(512, options.MaxTokens);
        Assert.Equal(50, options.OverlapTokens);
    }
}
