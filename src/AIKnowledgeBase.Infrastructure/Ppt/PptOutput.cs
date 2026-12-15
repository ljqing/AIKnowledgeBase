namespace AIKnowledgeBase.Infrastructure.Ppt;

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AIKnowledgeBase.Core;

/// <summary>PPT 输出目录、文件名与语言判定的公共规则。</summary>
public static partial class PptOutput
{
    public const string DefaultFolderName = "presentations";

    /// <summary>
    /// 解析输出目录：显式配置优先（支持环境变量与相对路径），否则落到应用数据目录下的 presentations。
    /// </summary>
    public static string ResolveDirectory(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var expanded = Environment.ExpandEnvironmentVariables(configured.Trim());
            return Path.GetFullPath(expanded, AppContext.BaseDirectory);
        }

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(appData))
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            appData = Path.Combine(profile, ".config");
        }
        return Path.Combine(appData, "AIKnowledgeBase", DefaultFolderName);
    }

    /// <summary>把标题清理成跨平台可用的文件名片段，去掉非法字符并限制长度。</summary>
    public static string SanitizeFileName(string? title, string fallback)
    {
        var source = string.IsNullOrWhiteSpace(title) ? fallback : title.Trim();
        var invalid = Path.GetInvalidFileNameChars();
        var buffer = new StringBuilder(source.Length);
        foreach (var ch in source)
        {
            var bad = char.IsControl(ch) || Array.IndexOf(invalid, ch) >= 0 ||
                      ch is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|';
            buffer.Append(bad ? ' ' : ch);
        }

        var cleaned = WhitespaceRegex().Replace(buffer.ToString(), " ").Trim(' ', '.', '_');
        if (cleaned.Length > 40)
            cleaned = cleaned[..40].TrimEnd(' ', '.', '_');
        return cleaned.Length == 0 ? fallback : cleaned;
    }

    /// <summary>在目标目录下生成不重名的 .pptx 路径。</summary>
    public static string CreateUniquePath(
        string directory, string? title, string fallbackFileName, DateTime? now = null)
    {
        Directory.CreateDirectory(directory);
        var stamp = (now ?? DateTime.Now).ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        var safe = SanitizeFileName(title, fallbackFileName);
        var candidate = Path.Combine(directory, $"{safe}_{stamp}.pptx");
        var suffix = 2;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(directory, $"{safe}_{stamp}_{suffix}.pptx");
            suffix++;
        }
        return candidate;
    }

    /// <summary>把请求语言归一化为受支持的两档。</summary>
    public static string NormalizeLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
            return Texts.DefaultCulture;
        return language.Trim().StartsWith("en", StringComparison.OrdinalIgnoreCase)
            ? Texts.EnglishCulture
            : Texts.DefaultCulture;
    }

    /// <summary>根据大纲正文推断演示语言：出现 CJK 字符按中文排版，否则按英文排版。</summary>
    public static string DetectLanguage(PptOutline outline)
    {
        var joined = new StringBuilder(outline.Title).Append(outline.Subtitle);
        foreach (var slide in outline.Slides)
        {
            joined.Append(slide.Title);
            foreach (var bullet in slide.Bullets)
                joined.Append(bullet);
        }
        return ContainsCjk(joined.ToString()) ? Texts.DefaultCulture : Texts.EnglishCulture;
    }

    public static bool ContainsCjk(string text)
    {
        foreach (var ch in text)
        {
            if (ch is >= '\u4e00' and <= '\u9fff' or >= '\u3400' and <= '\u4dbf' or >= '\uf900' and <= '\ufaff')
                return true;
        }
        return false;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
