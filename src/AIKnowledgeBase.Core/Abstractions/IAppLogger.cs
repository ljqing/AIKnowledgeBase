namespace AIKnowledgeBase.Core.Abstractions;

/// <summary>日志级别，由低到高。低于 <see cref="IAppLogger.MinimumLevel"/> 的事件不落盘。</summary>
public enum AppLogLevel
{
    Trace = 0,
    Debug = 1,
    Info = 2,
    Warn = 3,
    Error = 4,
    Fatal = 5
}

/// <summary>
/// 应用日志门面。Core / Infrastructure / App 三层统一通过它写日志，
/// 具体实现由装配层注入，业务代码不依赖任何日志框架。
/// 除写日志外还暴露运行时调级与最近日志读取，供设置页的「运行日志」面板使用。
/// </summary>
public interface IAppLogger
{
    /// <summary>当前最低记录级别，可在运行时调整（设置页切换后立即生效）。</summary>
    AppLogLevel MinimumLevel { get; set; }

    /// <summary>日志文件所在目录，供界面展示与「打开目录」使用。</summary>
    string LogDirectory { get; }

    bool IsEnabled(AppLogLevel level);

    /// <summary>写一条日志；category 用于区分模块（如 Chat、Indexing、App）。</summary>
    void Log(AppLogLevel level, string category, string message, Exception? exception = null);

    /// <summary>读取最近若干行日志（跨文件、按时间顺序），用于界面预览。</summary>
    IReadOnlyList<string> GetRecent(int maxLines = 200);

    /// <summary>把缓冲内容刷到磁盘。</summary>
    void Flush();
}

/// <summary>按级别的便捷写法，业务代码只需 <c>_log.Info("Chat", "...")</c>。</summary>
public static class AppLoggerExtensions
{
    public static void Trace(this IAppLogger logger, string category, string message, Exception? exception = null)
        => logger.Log(AppLogLevel.Trace, category, message, exception);

    public static void Debug(this IAppLogger logger, string category, string message, Exception? exception = null)
        => logger.Log(AppLogLevel.Debug, category, message, exception);

    public static void Info(this IAppLogger logger, string category, string message, Exception? exception = null)
        => logger.Log(AppLogLevel.Info, category, message, exception);

    public static void Warn(this IAppLogger logger, string category, string message, Exception? exception = null)
        => logger.Log(AppLogLevel.Warn, category, message, exception);

    public static void Error(this IAppLogger logger, string category, string message, Exception? exception = null)
        => logger.Log(AppLogLevel.Error, category, message, exception);

    public static void Fatal(this IAppLogger logger, string category, string message, Exception? exception = null)
        => logger.Log(AppLogLevel.Fatal, category, message, exception);
}

/// <summary>空实现：日志系统尚未初始化、初始化失败或单元测试替身，所有写入都被丢弃。</summary>
public sealed class NullAppLogger : IAppLogger
{
    public static readonly NullAppLogger Instance = new();

    public AppLogLevel MinimumLevel { get; set; } = AppLogLevel.Info;
    public string LogDirectory => "";
    public bool IsEnabled(AppLogLevel level) => false;
    public void Log(AppLogLevel level, string category, string message, Exception? exception = null) { }
    public IReadOnlyList<string> GetRecent(int maxLines = 200) => Array.Empty<string>();
    public void Flush() { }
}
