namespace AIKnowledgeBase.Infrastructure.Logging;

using System.Diagnostics;
using System.Globalization;
using System.Text;
using AIKnowledgeBase.Core.Abstractions;

/// <summary>
/// 零依赖文件日志实现：按天 + 按大小滚动、级别过滤、并发安全、过期清理、最近日志读取。
/// 日志写入失败一律静默降级，绝不因为日志本身的问题中断业务流程。
/// 文件命名：app-yyyyMMdd.log，超大小后为 app-yyyyMMdd-1.log、-2.log …
/// </summary>
public sealed class FileAppLogger : IAppLogger, IDisposable
{
    private const string Prefix = "app-";
    private const string Suffix = ".log";

    private readonly object _gate = new();
    private readonly string _directory;
    private readonly long _maxBytes;
    private readonly int _retentionDays;
    private readonly bool _debugOutput;
    private readonly Func<DateTime> _clock;

    private StreamWriter? _writer;
    private string? _currentPath;
    private DateTime _currentDate;
    private bool _disposed;

    public FileAppLogger(LoggingOptions? options = null)
    {
        var opt = options ?? new LoggingOptions();
        _directory = string.IsNullOrWhiteSpace(opt.Directory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "AIKnowledgeBase", "logs")
            : Path.GetFullPath(opt.Directory);
        _maxBytes = Math.Max(64 * 1024, opt.MaxFileBytes);
        _retentionDays = Math.Max(1, opt.RetentionDays);
        _debugOutput = opt.DebugOutput;
        _clock = opt.Clock;
        MinimumLevel = opt.MinimumLevel;

        Directory.CreateDirectory(_directory);
        CleanupExpired(_clock());
    }

    public AppLogLevel MinimumLevel { get; set; }

    public string LogDirectory => _directory;

    public bool IsEnabled(AppLogLevel level) => !_disposed && level >= MinimumLevel;

    public void Log(AppLogLevel level, string category, string message, Exception? exception = null)
    {
        if (!IsEnabled(level)) return;

        var now = _clock();
        var line = Format(now, level, category, message, exception);
        lock (_gate)
        {
            if (_disposed) return;
            try
            {
                EnsureWriter(now);
                _writer!.WriteLine(line);
                _writer.Flush();
                if (_debugOutput) Debug.WriteLine(line);
            }
            catch
            {
                // 日志目录不可写 / 磁盘满等：静默降级，不影响业务
            }
        }
    }

    public void Flush()
    {
        lock (_gate)
        {
            try { _writer?.Flush(); }
            catch { /* 忽略 */ }
        }
    }

    /// <summary>按文件名中的日期与序号排序，取最新的 3 个文件，返回最后 N 行。</summary>
    public IReadOnlyList<string> GetRecent(int maxLines = 200)
    {
        var take = Math.Max(1, Math.Min(maxLines, 2000));
        lock (_gate)
        {
            try { _writer?.Flush(); }
            catch { /* 忽略 */ }

            var files = Directory.EnumerateFiles(_directory, Prefix + "*" + Suffix)
                .OrderBy(p => ParseFileKey(p).Date)
                .ThenBy(p => ParseFileKey(p).Seq)
                .TakeLast(3)
                .ToList();

            var lines = new List<string>();
            foreach (var file in files)
            {
                try { lines.AddRange(ReadLinesShared(file)); }
                catch { /* 正在写入的文件可能短暂不可读 */ }
            }
            return lines.TakeLast(take).ToList();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            CloseWriter();
        }
    }

    /// <summary>
    /// 以 FileShare.ReadWrite 读取：默认 File.ReadLines 会请求独占读，
    /// 与日志写入流持有的句柄冲突，导致设置页预览读不到正在写的日志文件。
    /// </summary>
    private static IEnumerable<string> ReadLinesShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, new UTF8Encoding(false), true);
        string? line;
        while ((line = reader.ReadLine()) is not null)
            yield return line;
    }

    private void EnsureWriter(DateTime now)
    {
        var date = now.Date;
        if (_writer is not null && _currentDate == date && !IsFull()) return;

        CloseWriter();
        _currentDate = date;
        _currentPath = ResolvePath(now);
        var stream = new FileStream(_currentPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
    }

    private bool IsFull()
    {
        if (_currentPath is null) return false;
        try { return new FileInfo(_currentPath).Length >= _maxBytes; }
        catch { return false; }
    }

    /// <summary>找当天第一个还没写满的文件；都不合适就创建新的序号文件。</summary>
    private string ResolvePath(DateTime now)
    {
        var stamp = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        for (var seq = 0; ; seq++)
        {
            var path = Path.Combine(_directory,
                seq == 0 ? $"{Prefix}{stamp}{Suffix}" : $"{Prefix}{stamp}-{seq}{Suffix}");
            if (!File.Exists(path)) return path;
            try
            {
                if (new FileInfo(path).Length < _maxBytes) return path;
            }
            catch
            {
                return path;
            }
        }
    }

    private void CloseWriter()
    {
        if (_writer is null) return;
        try { _writer.Flush(); }
        catch { /* 忽略 */ }
        try { _writer.Dispose(); }
        catch { /* 忽略 */ }
        _writer = null;
    }

    private void CleanupExpired(DateTime now)
    {
        var cutoff = now.Date.AddDays(-_retentionDays);
        try
        {
            foreach (var path in Directory.EnumerateFiles(_directory, Prefix + "*" + Suffix))
            {
                var (date, _) = ParseFileKey(path);
                if (date == DateTime.MinValue || date >= cutoff) continue;
                try { File.Delete(path); }
                catch { /* 文件被占用时留到下次启动清理 */ }
            }
        }
        catch
        {
            // 目录不可枚举：不影响应用启动
        }
    }

    /// <summary>从 app-yyyyMMdd[-N].log 解析日期与序号，用于排序和过期判断。</summary>
    private static (DateTime Date, int Seq) ParseFileKey(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var rest = name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            ? name[Prefix.Length..]
            : name;
        var parts = rest.Split('-');
        var date = parts.Length > 0 && DateTime.TryParseExact(parts[0], "yyyyMMdd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : DateTime.MinValue;
        var seq = parts.Length > 1 && int.TryParse(parts[1], NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var n) ? n : 0;
        return (date, seq);
    }

    private static string Format(DateTime now, AppLogLevel level, string category,
        string message, Exception? exception)
    {
        var sb = new StringBuilder();
        sb.Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
        sb.Append(" [").Append(LevelName(level)).Append("] [").Append(category ?? "").Append("] ");
        sb.Append(message ?? "");

        if (exception is not null)
        {
            sb.Append('\n').Append("    ")
              .Append(exception.GetType().FullName).Append(": ").Append(exception.Message);
            if (!string.IsNullOrEmpty(exception.StackTrace))
                foreach (var line in exception.StackTrace.Split('\n'))
                    sb.Append('\n').Append("    ").Append(line.TrimEnd('\r'));
            if (exception.InnerException is not null)
                sb.Append('\n').Append("    ---> ")
                  .Append(exception.InnerException.GetType().FullName).Append(": ")
                  .Append(exception.InnerException.Message);
        }
        return sb.ToString();
    }

    private static string LevelName(AppLogLevel level) => level switch
    {
        AppLogLevel.Trace => "TRACE",
        AppLogLevel.Debug => "DEBUG",
        AppLogLevel.Info => "INFO",
        AppLogLevel.Warn => "WARN",
        AppLogLevel.Error => "ERROR",
        AppLogLevel.Fatal => "FATAL",
        _ => level.ToString().ToUpperInvariant()
    };
}
