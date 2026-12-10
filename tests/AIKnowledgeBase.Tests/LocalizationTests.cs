namespace AIKnowledgeBase.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIKnowledgeBase.Core;
using Xunit;

/// <summary>多语言资源与切换机制回归测试。</summary>
public class LocalizationTests
{
    private static Dictionary<string, string> Load(string culture)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Strings", culture + ".json");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))
               ?? new Dictionary<string, string>();
    }

    private static string[] Placeholders(string text) => Regex
        .Matches(text, @"\{(\d+|[A-Za-z_][A-Za-z0-9_]*)\}")
        .Select(m => m.Value)
        .OrderBy(v => v, StringComparer.Ordinal)
        .ToArray();

    /// <summary>两种语言必须拥有一致的 key 集合与占位符，否则格式化会抛异常或显示 key。</summary>
    [Fact]
    public void ChineseAndEnglishResources_HaveSameKeysAndPlaceholders()
    {
        var zh = Load(Texts.DefaultCulture);
        var en = Load(Texts.EnglishCulture);

        Assert.NotEmpty(zh);
        Assert.Equal(zh.Count, en.Count);
        Assert.Empty(zh.Keys.Except(en.Keys));
        Assert.Empty(en.Keys.Except(zh.Keys));

        foreach (var key in zh.Keys)
            Assert.Equal(Placeholders(zh[key]), Placeholders(en[key]));
    }

    [Fact]
    public void SetCulture_SwitchesTextsAndIncrementsRevision()
    {
        Texts.SetCulture(Texts.DefaultCulture);
        var revision = Texts.Revision;
        var chinese = Texts.Get("nav.chat");

        try
        {
            Texts.SetCulture(Texts.EnglishCulture);

            Assert.Equal(Texts.EnglishCulture, Texts.Culture);
            Assert.Equal("Chat", Texts.Get("nav.chat"));
            Assert.NotEqual(chinese, Texts.Get("nav.chat"));
            Assert.Equal("Knowledge base “Demo” created", Texts.Format("knowledgebase.0072", "Demo"));
            Assert.True(Texts.Revision > revision);
        }
        finally
        {
            Texts.SetCulture(Texts.DefaultCulture);
        }
    }

    /// <summary>
    /// 顶栏语言按钮的悬停提示要随切换方向变化。直接查资源字典格式化，不改动全局语言，
    /// 避免与并行运行的其他用例抢语言状态。
    /// </summary>
    [Fact]
    public void LanguageToggleTooltip_RendersTargetLanguageName()
    {
        var zh = Load(Texts.DefaultCulture);
        var en = Load(Texts.EnglishCulture);

        Assert.Equal("切换到 English", string.Format(zh["xaml.0089"], "English"));
        Assert.Equal("Switch to 简体中文", string.Format(en["xaml.0089"], "简体中文"));
    }

    /// <summary>识别历史数据里的占位标题要用「指定语言」取文案，不能受当前语言影响。</summary>
    [Fact]
    public void GetIn_ReturnsTextOfRequestedCulture()
    {
        Assert.Equal("新对话", Texts.GetIn(Texts.DefaultCulture, "chat.0025"));
        Assert.Equal("New chat", Texts.GetIn(Texts.EnglishCulture, "chat.0025"));
        // 缺失 key 回退当前语言的取值，不抛异常
        Assert.False(string.IsNullOrWhiteSpace(Texts.GetIn(Texts.EnglishCulture, "chat.0025")));
        Assert.Equal("chat.__missing__", Texts.GetIn(Texts.EnglishCulture, "chat.__missing__"));
    }

    /// <summary>没有对应资源文件时保留中文，避免界面直接显示资源 key。</summary>
    [Fact]
    public void UnknownCulture_FallsBackToChinese()
    {
        Texts.SetCulture("fr-FR");
        try
        {
            Assert.Equal("知识库", Texts.Get("nav.knowledge"));
        }
        finally
        {
            Texts.SetCulture(Texts.DefaultCulture);
        }
    }
}
