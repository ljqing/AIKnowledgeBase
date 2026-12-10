namespace AIKnowledgeBase.App.Services;

using System;
using Avalonia.Data;
using Avalonia.Markup.Xaml;

/// <summary>
/// XAML 文案标记扩展：Text="{svc:Text nav.knowledge}"。
/// 返回绑定到 LocalizationService.Revision 的 Binding：文案按 key 解析，
/// 切换语言后所有绑定自动刷新，XAML 写法保持不变。
/// </summary>
public sealed class TextExtension : MarkupExtension
{
    public string Key { get; set; } = "";

    public TextExtension() { }

    public TextExtension(string key) => Key = key;

    public override object ProvideValue(IServiceProvider serviceProvider)
        => new Binding(nameof(LocalizationService.Revision))
        {
            Source = LocalizationService.Instance,
            Converter = TextKeyConverter.Instance,
            ConverterParameter = Key
        };
}
