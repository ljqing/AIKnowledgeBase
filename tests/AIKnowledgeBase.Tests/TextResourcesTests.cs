namespace AIKnowledgeBase.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using AIKnowledgeBase.Core;
using Xunit;

/// <summary>文案资源从外部文件读取的机制回归测试。</summary>
public class TextResourcesTests
{
    [Fact]
    public void Get_ReadsTextFromExternalFile()
    {
        Texts.Load();
        Assert.Equal("知识库", Texts.Get("nav.knowledge"));
    }

    [Fact]
    public void Format_FillsIndexedPlaceholders()
    {
        Texts.Load();
        Assert.Equal("知库 · 浅色", Texts.Format("mainwindow.version", "浅色"));
    }

    [Fact]
    public void Render_ReplacesNamedPlaceholdersInPromptTemplate()
    {
        Texts.Load();
        var rendered = Texts.Render("prompt.direct",
            ("toolPrompt", "TOOLS"), ("evidence", "EVIDENCE"));

        Assert.Contains("TOOLS", rendered);
        Assert.Contains("EVIDENCE", rendered);
        Assert.DoesNotContain("{toolPrompt}", rendered);
        Assert.DoesNotContain("{evidence}", rendered);
    }

    [Fact]
    public void DynamicDataKeys_RemainResolvable()
    {
        Texts.Load();
        Assert.True(Texts.Contains("country.china"));
        Assert.True(Texts.Contains("weather.code.0"));
        Assert.Equal("中国", Texts.Get("country.china"));
        Assert.Equal("晴", Texts.Get("weather.code.0"));
    }

    [Fact]
    public void MissingKey_ReturnsKeyItself()
    {
        Texts.Load();
        Assert.Equal("not.a.real.key", Texts.Get("not.a.real.key"));
    }

    [Fact]
    public void DocumentCountTemplate_FormatsNumber()
    {
        Texts.Load();
        Assert.Equal("3 个文档", Texts.Format("kb.documentcount", 3));
    }

    /// <summary>顶部配置卡片收起态摘要与按钮文案必须可解析，避免界面直接显示 key。</summary>
    [Fact]
    public void ChatConfigKeys_AreResolvable()
    {
        Texts.Load();
        foreach (var key in new[]
                 {
                     "chat.config.summary", "chat.config.kbOn", "chat.config.kbOff",
                     "chat.config.collapse", "chat.config.expand"
                 })
            Assert.True(Texts.Contains(key), key);

        var summary = Texts.Format("chat.config.summary", "引擎", "直接回答",
            Texts.Format("chat.config.kbOn", Texts.Get("chat.allKnowledgeBases")));
        Assert.Contains("引擎", summary);
        Assert.Contains("直接回答", summary);
        Assert.Contains("全部知识库", summary);
    }

    /// <summary>主侧边栏与会话列表折叠态的按钮文案必须可解析，避免按钮直接显示 key。</summary>
    [Fact]
    public void SidebarCollapseKeys_AreResolvable()
    {
        Texts.Load();
        foreach (var key in new[]
                 {
                     "sidebar.collapse", "sidebar.expand",
                     "sidebar.collapseGlyph", "sidebar.expandGlyph",
                     "sidebar.compact.knowledge", "sidebar.compact.documents",
                     "sidebar.compact.chat", "sidebar.compact.models",
                     "sidebar.compact.settings",
                     "chat.conversations.collapse", "chat.conversations.expand"
                 })
        {
            Assert.True(Texts.Contains(key), key);
            Assert.NotEqual(key, Texts.Get(key));
        }

        Assert.Equal("«", Texts.Get("sidebar.collapseGlyph"));
        Assert.Equal("»", Texts.Get("sidebar.expandGlyph"));
        Assert.Single(Texts.Get("sidebar.compact.chat"));
    }

    /// <summary>
    /// 防止把 XAML 标记扩展（如带 StringFormat 的 Binding）误当成静态文案抽进资源文件，
    /// 否则界面会直接显示绑定表达式原文。
    /// </summary>
    [Fact]
    public void ResourceValues_AreNotXamlMarkupExtensions()
    {
        var path = Path.Combine(AppContext.BaseDirectory, Texts.DefaultRelativePath);
        var map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path))
                  ?? new Dictionary<string, string>();

        Assert.DoesNotContain(map, kv =>
            kv.Value.Contains("{Binding", StringComparison.OrdinalIgnoreCase) ||
            kv.Value.Contains("StringFormat", StringComparison.OrdinalIgnoreCase) ||
            kv.Value.Contains("{svc:", StringComparison.OrdinalIgnoreCase));
    }
}
