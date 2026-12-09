namespace AIKnowledgeBase.Core;

using System.Collections.Generic;
using System.IO;
using System.Text.Json;

/// <summary>
/// 运行时文案资源门面。所有面向用户或模型的中文文本统一放在外部 JSON 文件中，
/// 代码只保留资源键，便于修改文案与后续多语言扩展。
/// 文件默认位于程序基目录下的 Strings/zh-CN.json（由 Directory.Build.props 随构建复制）。
/// </summary>
public static class Texts
{
    /// <summary>默认资源文件相对路径。</summary>
    public const string DefaultRelativePath = "Strings/zh-CN.json";

    private static readonly object Gate = new();
    private static Dictionary<string, string> _map = new(StringComparer.OrdinalIgnoreCase);
    private static bool _loaded;

    /// <summary>从指定路径（默认程序基目录）加载/重新加载文案资源。</summary>
    public static void Load(string? path = null)
    {
        var full = path ?? Path.Combine(AppContext.BaseDirectory, DefaultRelativePath);
        Dictionary<string, string> map;
        if (File.Exists(full))
        {
            var json = File.ReadAllText(full);
            map = JsonSerializer.Deserialize<Dictionary<string, string>>(json)
                  ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        else
        {
            map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        lock (Gate)
        {
            _map = map;
            _loaded = true;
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

    private static void EnsureLoaded()
    {
        lock (Gate)
        {
            if (_loaded) return;
        }
        Load();
    }
}
