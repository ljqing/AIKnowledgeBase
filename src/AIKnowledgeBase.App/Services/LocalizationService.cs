namespace AIKnowledgeBase.App.Services;

using System.ComponentModel;
using System.IO;
using System.Text.Json;
using AIKnowledgeBase.Core;

/// <summary>
/// 界面语言服务：单例。XAML 绑定监听 Revision 变化即可在切换语言后即时刷新文案；
/// 用户选择持久化到 %APPDATA%/AIKnowledgeBase/ui-settings.json。
/// </summary>
public sealed class LocalizationService : INotifyPropertyChanged
{
    public static LocalizationService Instance { get; } = new();

    /// <summary>语言名称用各自语言表示（「简体中文」/「English」），属专名不做翻译。</summary>
    public IReadOnlyList<LanguageChoice> Languages { get; } = new[]
    {
        new LanguageChoice(Texts.DefaultCulture, "简体中文", "中"),
        new LanguageChoice(Texts.EnglishCulture, "English", "EN")
    };

    public string Culture => Texts.Culture;

    /// <summary>
    /// 一键切换按钮指向的语言：当前是中文时指向英文，反之指向中文。
    /// 按钮上显示它的 <see cref="LanguageChoice.ShortLabel"/>，即「点一下会变成什么」。
    /// </summary>
    public LanguageChoice NextLanguage
        => Languages.FirstOrDefault(language => !IsCurrent(language)) ?? Languages[0];

    /// <summary>文案版本号，TextExtension 的绑定以此触发刷新。</summary>
    public int Revision => Texts.Revision;

    public event PropertyChangedEventHandler? PropertyChanged;

    private LocalizationService()
    {
        Texts.CultureChanged += () =>
        {
            OnPropertyChanged(nameof(Culture));
            OnPropertyChanged(nameof(Revision));
            OnPropertyChanged(nameof(NextLanguage));
        };
    }

    /// <summary>启动时读取偏好；无有效偏好时默认中文。</summary>
    public void LoadPreference()
    {
        Texts.SetCulture(ReadPreference());
    }

    public void ChangeCulture(string culture)
    {
        Texts.SetCulture(culture);
        WritePreference(culture);
    }

    /// <summary>在支持的语言之间循环切换一次（顶层工具条的语言按钮用）。</summary>
    public void ToggleCulture() => ChangeCulture(NextLanguage.Culture);

    private static bool IsCurrent(LanguageChoice language)
        => string.Equals(language.Culture, Texts.Culture, StringComparison.OrdinalIgnoreCase);

    private void OnPropertyChanged(string name)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static string PreferencePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "AIKnowledgeBase", "ui-settings.json");

    private static string ReadPreference()
    {
        try
        {
            if (File.Exists(PreferencePath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(PreferencePath));
                if (doc.RootElement.TryGetProperty("culture", out var element))
                {
                    var culture = element.GetString();
                    if (!string.IsNullOrWhiteSpace(culture) && Texts.SupportedCultures.Contains(culture))
                        return culture;
                }
            }
        }
        catch { /* 偏好损坏时回退默认语言 */ }
        return Texts.DefaultCulture;
    }

    private static void WritePreference(string culture)
    {
        try
        {
            var dir = Path.GetDirectoryName(PreferencePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(PreferencePath, JsonSerializer.Serialize(new { culture }));
        }
        catch { /* 写偏好失败不影响本次切换 */ }
    }
}

/// <summary>
/// 语言下拉项，避免 ComboBox 直接绑语言标识字符串。
/// <paramref name="ShortLabel"/> 是给紧凑按钮用的短代号（「中」/「EN」）。
/// </summary>
public sealed record LanguageChoice(string Culture, string DisplayName, string ShortLabel);
