namespace AIKnowledgeBase.Core;

using System.Collections.Generic;
using System.IO;
using System.Text.Json;

/// <summary>
/// 运行时文案资源门面。所有面向用户或模型的文本统一放在外部 JSON 文件中，
/// 代码只保留资源键。支持 zh-CN / en-US，切换语言时递增 Revision 并发出通知，
/// UI 绑定据此即时刷新；英文资源缺失的 key 自动回退到中文。
/// </summary>
public static class Texts
{
    /// <summary>默认（中文）资源文件相对路径。</summary>
    public const string DefaultRelativePath = "Strings/zh-CN.json";
    public const string DefaultCulture = "zh-CN";
    public const string EnglishCulture = "en-US";

    private static readonly object Gate = new();
    private static Dictionary<string, string> _map = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>按语言缓存原始资源，供 GetIn 在不切换当前语言的情况下取文案。</summary>
    private static readonly Dictionary<string, Dictionary<string, string>> _cultureMaps =
        new(StringComparer.OrdinalIgnoreCase);
    private static bool _loaded;
    private static string _culture = DefaultCulture;
    private static int _revision;

    /// <summary>当前语言标识。</summary>
    public static string Culture
    {
        get { lock (Gate) return _culture; }
    }

    /// <summary>文案版本号；每次加载或切换语言都会递增，供 UI 绑定监听。</summary>
    public static int Revision
    {
        get { lock (Gate) return _revision; }
    }

    /// <summary>受支持的语言列表。</summary>
    public static IReadOnlyList<string> SupportedCultures { get; } = new[] { DefaultCulture, EnglishCulture };

    /// <summary>语言或文案重载后触发，UI 绑定据此刷新。</summary>
    public static event Action? CultureChanged;

    /// <summary>从指定路径（默认程序基目录的中文资源）加载/重新加载文案资源。</summary>
    public static void Load(string? path = null)
    {
        var full = path ?? Path.Combine(AppContext.BaseDirectory, DefaultRelativePath);
        var map = ReadMap(full);
        lock (Gate)
        {
            _map = map;
            _loaded = true;
            _revision++;
        }
        CultureChanged?.Invoke();
    }

    /// <summary>
    /// 切换语言：{culture}.json 覆盖中文基线，缺失项保留中文。
    /// </summary>
    public static void SetCulture(string culture, string? baseDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(culture)) culture = DefaultCulture;
        var dir = baseDirectory ?? AppContext.BaseDirectory;
        var fallback = ReadMap(Path.Combine(dir, DefaultRelativePath));
        var map = fallback;

        if (!string.Equals(culture, DefaultCulture, StringComparison.OrdinalIgnoreCase))
        {
            var localized = ReadMap(Path.Combine(dir, "Strings", culture + ".json"));
            if (localized.Count > 0)
            {
                map = new Dictionary<string, string>(fallback, StringComparer.OrdinalIgnoreCase);
                foreach (var (key, value) in localized)
                    map[key] = value;
            }
        }

        lock (Gate)
        {
            _culture = culture;
            _map = map;
            _loaded = true;
            _revision++;
        }
        CultureChanged?.Invoke();
    }

    private static Dictionary<string, string> ReadMap(string full)
    {
        if (!File.Exists(full))
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(full))
                      ?? new Dictionary<string, string>();
            return new Dictionary<string, string>(raw, StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>按 key 取文案；缺失时返回 key 本身，便于排查缺失项。</summary>
    public static string Get(string key)
    {
        EnsureLoaded();
        lock (Gate) return _map.TryGetValue(key, out var value) ? value : key;
    }

    /// <summary>按 key 取文案并用 string.Format 填充 {0}、{1} 等占位符。</summary>
    public static string Format(string key, params object?[] args)
    {
        EnsureLoaded();
        string template;
        lock (Gate) template = _map.TryGetValue(key, out var value) ? value : key;
        return args.Length == 0 ? template : string.Format(template, args);
    }

    /// <summary>
    /// 按 key 取模板并把 {name} 形式的命名占位符替换为对应值。
    /// 用于多行提示词模板，避免用 {0}/{1} 破坏可读性。
    /// </summary>
    public static string Render(string key, params (string Name, string Value)[] vars)
    {
        var template = Get(key);
        foreach (var (name, value) in vars)
            template = template.Replace("{" + name + "}", value);
        return template;
    }

    /// <summary>当前资源文件中是否包含指定 key。</summary>
    public static bool Contains(string key)
    {
        EnsureLoaded();
        lock (Gate) return _map.ContainsKey(key);
    }

    /// <summary>
    /// 按指定语言取文案，不受当前语言影响。用于识别历史数据里按另一种语言写入的
    /// 占位文案（例如切换语言前创建的「新对话」会话标题），缺失时回退当前语言。
    /// </summary>
    public static string GetIn(string culture, string key)
    {
        var map = ReadCultureMap(culture);
        lock (Gate)
            if (map.TryGetValue(key, out var value)) return value;
        return Get(key);
    }

    private static Dictionary<string, string> ReadCultureMap(string culture)
    {
        lock (Gate)
            if (_cultureMaps.TryGetValue(culture, out var cached)) return cached;

        var map = ReadMap(Path.Combine(AppContext.BaseDirectory, "Strings", culture + ".json"));
        lock (Gate) _cultureMaps[culture] = map;
        return map;
    }

    private static void EnsureLoaded()
    {
        lock (Gate)
        {
            if (_loaded) return;
        }
        Load();
    }
}
