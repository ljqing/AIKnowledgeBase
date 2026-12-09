namespace AIKnowledgeBase.App.Services;

using System;
using AIKnowledgeBase.Core;
using Avalonia.Markup.Xaml;

/// <summary>
/// XAML 文案标记扩展：Text="{svc:Text nav.knowledge}"。
/// 文案在解析时从外部资源文件读取，XAML 中不再硬编码中文。
/// </summary>
public sealed class TextExtension : MarkupExtension
{
    public string Key { get; set; } = "";

    public TextExtension() { }

    public TextExtension(string key) => Key = key;

    public override object ProvideValue(IServiceProvider serviceProvider) => Texts.Get(Key);
}
