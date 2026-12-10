namespace AIKnowledgeBase.App.Services;

using System;
using System.Globalization;
using AIKnowledgeBase.Core;
using Avalonia.Data;
using Avalonia.Data.Converters;

/// <summary>
/// 把语言版本号转换为指定 key 的文案。版本号本身不参与显示，
/// 仅作为绑定源，使语言切换时所有 {svc:Text} 绑定重新求值。
/// </summary>
public sealed class TextKeyConverter : IValueConverter
{
    public static readonly TextKeyConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => parameter is string key ? Texts.Get(key) : string.Empty;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => BindingOperations.DoNothing;
}
