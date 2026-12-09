namespace AIKnowledgeBase.App.Services;

using Avalonia;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using SukiUI;
using SukiUI.Models;
using AIKnowledgeBase.Core;

/// <summary>
/// 主题切换：基于 SukiUI 主题（提供控件模板与深浅切换），叠加应用自有资源字典
/// （Assets/Themes 下的 HandyControl 风格蓝白配色）。键名两套完全一致，控件用 DynamicResource 引用即可实时换色。
/// </summary>
public static class ThemeService
{
    private const string LightUri = "avares://AIKnowledgeBase/Assets/Themes/Light.axaml";
    private const string DarkUri = "avares://AIKnowledgeBase/Assets/Themes/Dark.axaml";

    // 应用自有资源字典的标记 Uri，用于识别并替换，避免误删 SukiTheme 控件主题。
    private static readonly HashSet<string> ThemeUris =
        new(StringComparer.OrdinalIgnoreCase) { LightUri, DarkUri };

    // HandyControl 风格蓝白：SukiUI 底层控件也跟随同一主色，避免与自有字典割裂。
    private static readonly SukiColorTheme BrandColorTheme =
        new(Texts.Get("theme.0001"), Color.FromArgb(255, 0x2E, 0x7B, 0xE6), Color.FromArgb(255, 0x00, 0xA3, 0xC4));

    public static void ApplyConfiguredTheme(Application app)
    {
        // TODO: 从 appsettings.json 读取 theme（Light / Dark / System）
        Apply(app, "Light");
    }

    public static void Apply(Application app, string theme)
    {
        var isDark = string.Equals(theme, "Dark", StringComparison.OrdinalIgnoreCase);
        var uri = isDark ? DarkUri : LightUri;

        // 1) SukiUI 深浅切换（其 GetInstance 从 Application.Styles 中取 SukiTheme 单例）。
        var suki = SukiTheme.GetInstance(app);
        suki.ChangeBaseTheme(isDark ? ThemeVariant.Dark : ThemeVariant.Light);
        suki.AddColorTheme(BrandColorTheme);
        suki.ChangeColorTheme(BrandColorTheme);

        // 2) 只移除旧的应用资源字典，保留 SukiTheme（它提供所有控件模板）。
        //    绝不能 Clear()：清掉 SukiTheme 会让 TextBox 等控件失去模板，
        //    变成无边框、无 placeholder 的空白块，看起来像"无法点击"。
        for (var i = app.Styles.Count - 1; i >= 0; i--)
        {
            if (app.Styles[i] is StyleInclude inc && IsThemeStyle(inc))
                app.Styles.RemoveAt(i);
        }

        app.Styles.Add(new StyleInclude(new Uri("avares://AIKnowledgeBase/"))
        {
            Source = new Uri(uri)
        });
    }

    private static bool IsThemeStyle(StyleInclude include)
    {
        var source = include.Source?.OriginalString;
        return source is not null && ThemeUris.Contains(source);
    }
}
