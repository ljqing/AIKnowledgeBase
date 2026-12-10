namespace AIKnowledgeBase.Infrastructure.Logging;

using AIKnowledgeBase.Core.Abstractions;

/// <summary>
/// 文件日志配置。Clock 可注入，便于单元测试验证跨天滚动与过期清理，
/// 生产环境默认取本机当前时间。
/// </summary>
public sealed class LoggingOptions
{
    /// <summary>最低记录级别，默认 Info。</summary>
    public AppLogLevel MinimumLevel { get; init; } = AppLogLevel.Info;

    /// <summary>日志目录；为空则用 %APPDATA%/AIKnowledgeBase/logs（跨平台取应用数据目录）。</summary>
    public string Directory { get; init; } = "";

    /// <summary>日志保留天数，默认 14 天，启动时清理更早的文件。</summary>
    public int RetentionDays { get; init; } = 14;

    /// <summary>单个日志文件大小上限，超限自动切分序号文件，默认 5 MB。</summary>
    public long MaxFileBytes { get; init; } = 5L * 1024 * 1024;

    /// <summary>是否同时输出到调试器（Debug.WriteLine），默认开启。</summary>
    public bool DebugOutput { get; init; } = true;

    /// <summary>时间源，仅测试需要替换。</summary>
    public Func<DateTime> Clock { get; init; } = () => DateTime.Now;
}
