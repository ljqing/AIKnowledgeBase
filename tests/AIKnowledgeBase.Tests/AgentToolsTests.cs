namespace AIKnowledgeBase.Tests;

using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Tools;
using Xunit;

/// <summary>Agent 新增工具的解析与执行测试（不依赖浏览器与外部网络）。</summary>
public class AgentToolsTests
{
    [Fact]
    public async Task TimeTool_Local_ReturnsReadableTime()
    {
        var tool = new TimeTool();
        var result = await tool.ExecuteAsync("");

        Assert.Contains("当前时间", result);
        Assert.Contains("ISO 8601", result);
        Assert.Contains("Unix 时间戳", result);
        Assert.Contains("本地", result);
    }

    [Fact]
    public async Task TimeTool_Utc_UsesUtcZone()
    {
        var tool = new TimeTool();
        var result = await tool.ExecuteAsync("utc");

        Assert.Contains("UTC", result);
        Assert.Contains("UTC+00:00", result);
    }

    [Fact]
    public async Task TimeTool_JsonTimezone_AndFormat()
    {
        var tool = new TimeTool();
        var result = await tool.ExecuteAsync("{\"timezone\":\"Asia/Shanghai\",\"format\":\"yyyy-MM-dd\"}");

        Assert.Contains("Asia/Shanghai", result);
        Assert.Contains("UTC+08:00", result);
    }

    [Fact]
    public async Task TimeTool_InvalidTimezone_FallsBackToLocal()
    {
        var tool = new TimeTool();
        var result = await tool.ExecuteAsync("Not/AZone");

        Assert.Contains("已回退", result);
        Assert.Contains("当前时间", result);
    }

    [Theory]
    [InlineData("time()", "time", "")]
    [InlineData("time(utc)", "time", "utc")]
    [InlineData("当前时间", "time", "")]
    [InlineData("Action: web_search(今天的天气)", "web_search", "今天的天气")]
    [InlineData("联网搜索(OpenAI 最新模型)", "web_search", "OpenAI 最新模型")]
    [InlineData("search(知识库关键词)", "search", "知识库关键词")]
    [InlineData("memory({\"action\":\"search\"})", "memory", "{\"action\":\"search\"}")]
    [InlineData("ip()", "ip", "")]
    [InlineData("ip(8.8.8.8)", "ip", "8.8.8.8")]
    [InlineData("weather(北京)", "weather", "北京")]
    [InlineData("Action: 天气(上海)", "weather", "上海")]
    public void ParseAction_RecognizesAllTools(string text, string expectedTool, string expectedInput)
    {
        var action = AgentOutputParser.ParseAction(text);

        Assert.NotNull(action);
        Assert.Equal(expectedTool, action.ToolName);
        Assert.Equal(expectedInput, action.Input);
    }

    [Fact]
    public void ParseAction_PlainQuestion_IsNotTreatedAsTimeTool()
    {
        Assert.Null(AgentOutputParser.ParseAction("当前时间是什么？"));
    }

    [Fact]
    public void ParseAction_OrdinaryIpSentence_IsNotToolCall()
    {
        Assert.Null(AgentOutputParser.ParseAction("IP 地址是 8.8.8.8"));
        Assert.Null(AgentOutputParser.ParseAction("天气不错，适合出门"));
    }
}
