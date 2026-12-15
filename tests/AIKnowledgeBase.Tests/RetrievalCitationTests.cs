namespace AIKnowledgeBase.Tests;

using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using Xunit;

/// <summary>检索门槛之外的两道判断：本轮该不该查资料、答案是否真的用到了资料。</summary>
public class RetrievalCitationTests
{
    private static SearchResult Hit(string content, double score = 0.6) => new()
    {
        Chunk = new TextChunk
        {
            DocumentId = Guid.NewGuid(),
            KnowledgeBaseId = Guid.NewGuid(),
            Content = content,
            DocumentName = "教材.pdf",
            SourceLocation = "第 1 页"
        },
        Score = score
    };

    #region QueryIntent

    [Theory]
    [InlineData("你是谁")]
    [InlineData("你叫什么名字")]
    [InlineData("你能做什么")]
    [InlineData("你好")]
    [InlineData("谢谢")]
    [InlineData("今天几号")]
    [InlineData("现在几点")]
    [InlineData("hello")]
    public void QueryIntent_SkipsSearch_ForChitChatAndSystemQuestions(string question)
        => Assert.False(QueryIntent.ShouldSearchKnowledge(question));

    [Theory]
    [InlineData("面积的单位是什么")]
    [InlineData("火烧云是什么样子的")]
    [InlineData("小蝌蚪是怎样长大的")]
    [InlineData("你好，请问面积的单位是什么")] // 寒暄后面带真问题，仍要检索
    [InlineData("你是谁？请顺便说一下面积单位")] // 身份提问 + 真问题
    public void QueryIntent_Searches_ForRealQuestions(string question)
        => Assert.True(QueryIntent.ShouldSearchKnowledge(question));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("？？？")]
    public void QueryIntent_SkipsSearch_ForEmptyOrPunctuationOnly(string question)
        => Assert.False(QueryIntent.ShouldSearchKnowledge(question));

    [Theory]
    [InlineData("who are you")]
    [InlineData("What time is it?")]
    [InlineData("thanks")]
    [InlineData("hi there")]
    public void QueryIntent_SkipsSearch_ForEnglishChitChatAndTime(string question)
        => Assert.False(QueryIntent.ShouldSearchKnowledge(question));

    [Theory]
    [InlineData("This is a question about area units")] // "hi" 不能误匹配 "this"
    [InlineData("What is the capital of France?")]
    [InlineData("What time is it in Beijing when it is noon in London?")] // 时间短语后带真实问题
    public void QueryIntent_Searches_ForEnglishRealQuestions(string question)
        => Assert.True(QueryIntent.ShouldSearchKnowledge(question));

    #endregion

    #region CitationGrounding

    [Fact]
    public void Grounding_RejectsIdentityAnswer_ThatUsesNoSource()
    {
        var chunks = new[]
        {
            Hit("位置与方向（一）人民英雄纪念碑在天安门的南面。"),
            Hit("面积单位间的进率相邻两个常用面积单位之间的进率是100。")
        };
        var answer = "我是问答助手，可以帮你解答问题、检索资料。有什么想了解的，尽管问我。";

        Assert.False(CitationGrounding.IsGrounded(answer, chunks));
    }

    [Fact]
    public void Grounding_AcceptsAnswer_SharingSourceText()
    {
        var chunks = new[] { Hit("面积的单位有平方厘米、平方分米和平方米。") };
        var answer = "面积的单位有平方厘米、平方分米和平方米，常用的还有公顷和平方千米。";

        Assert.True(CitationGrounding.IsGrounded(answer, chunks));
    }

    [Fact]
    public void Grounding_KeepsShortAnswers_EvenWithoutLongOverlap()
    {
        // "100"这种极简事实回答不该因为没有 4 字重合而被判为无依据
        var chunks = new[] { Hit("相邻两个常用面积单位之间的进率是100。") };

        Assert.True(CitationGrounding.IsGrounded("100", chunks));
        Assert.True(CitationGrounding.IsGrounded("进率是100。", chunks));
    }

    [Fact]
    public void Grounding_RejectsLongAnswer_WhenNoSourceGiven()
        => Assert.False(CitationGrounding.IsGrounded(
            "面积的单位有平方厘米和平方分米，换算时要乘或除以进率一百。", Array.Empty<SearchResult>()));

    [Fact]
    public void Grounding_RejectsEnglishIdentityAnswer_ThatUsesNoSource()
    {
        var chunks = new[] { Hit("位置与方向（一）人民英雄纪念碑在天安门的南面。") };
        var answer = "I am a Q&A assistant that can answer questions and search your knowledge base. How can I help you today?";

        Assert.False(CitationGrounding.IsGrounded(answer, chunks));
    }

    [Fact]
    public void Grounding_AcceptsEnglishAnswer_SharingSourceText()
    {
        var chunks = new[]
        {
            Hit("Area is measured in square units such as square centimeters and square meters.")
        };
        var answer = "Area is measured in square units such as square centimeters and square meters, and larger areas use hectares.";

        Assert.True(CitationGrounding.IsGrounded(answer, chunks));
    }

    [Fact]
    public void Grounding_RejectsChineseAnswer_WhoseNumberingMatchesVocabularyList()
    {
        // 实际回归：问「四年级下册第三课是啥」，回答里的编号与二年级词语表序号
        // 撞出 "1 2 3" 三元组，曾把二年级词语表页码挂成参考资料
        var chunks = new[]
        {
            Hit("词语表课文 1 看见 2 天空 3 办法 课文 1 花园 2 杨树 3 写字 4 农事 课文 4 一同 5 评奖 6 出国")
        };
        var answer = "第三课是《天窗》。\n"
            + "- 课后三题：1. 天窗在哪？2. 什么情况下？3. 体会句子。\n"
            + "第一单元课文顺序：1→2→3→4，本课是 3。";

        Assert.False(CitationGrounding.IsGrounded(answer, chunks));
    }

    [Fact]
    public void Grounding_KeepsShortEnglishAnswers()
    {
        var chunks = new[] { Hit("Area is measured in square units.") };

        Assert.True(CitationGrounding.IsGrounded("square meter", chunks));
    }

    #endregion
}