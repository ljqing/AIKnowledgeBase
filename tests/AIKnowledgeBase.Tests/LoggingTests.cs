namespace AIKnowledgeBase.Tests;

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Infrastructure.Logging;
using Xunit;

/// <summary>
/// 文件日志回归测试：级别过滤、异常落盘、跨天滚动、并发安全、
/// 最近日志读取与过期清理。测试目录用完即删。
/// </summary>
public class LoggingTests
{
    private sealed class Fixture : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(),
            "aikb-log-" + Guid.NewGuid().ToString("N"));

        public DateTime Now { get; set; } = new(2026, 12, 10, 9, 30, 0);

        public FileAppLogger Create(LoggingOptions? options = null)
        {
            System.IO.Directory.CreateDirectory(Directory);
            var opt = options ?? new LoggingOptions();
            return new FileAppLogger(new LoggingOptions
            {
                MinimumLevel = opt.MinimumLevel,
                Directory = Directory,
                RetentionDays = opt.RetentionDays,
                MaxFileBytes = opt.MaxFileBytes,
                DebugOutput = false,
                Clock = () => Now
            });
        }

        public string[] LogFiles() => System.IO.Directory.Exists(Directory)
            ? System.IO.Directory.GetFiles(Directory, "app-*.log")
            : Array.Empty<string>();

        public string ReadAll()
        {
            var sb = new System.Text.StringBuilder();
            foreach (var file in LogFiles().OrderBy(f => f, StringComparer.Ordinal))
            {
                // 与生产一致：日志写入流仍打开时，必须用共享读
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                sb.Append(reader.ReadToEnd());
            }
            return sb.ToString();
        }

        public void Dispose()
        {
            try { System.IO.Directory.Delete(Directory, recursive: true); }
            catch { /* 临时目录清理失败不影响测试结果 */ }
        }
    }

    [Fact]
    public void WritesLevelCategoryMessageAndException()
    {
        using var fx = new Fixture();
        using var logger = fx.Create();

        logger.Error("Chat", "生成失败", new InvalidOperationException("连接被拒绝"));

        var text = fx.ReadAll();
        Assert.Contains("[ERROR]", text);
        Assert.Contains("[Chat]", text);
        Assert.Contains("生成失败", text);
        Assert.Contains("InvalidOperationException", text);
        Assert.Contains("连接被拒绝", text);
        Assert.Single(fx.LogFiles());
    }

    [Fact]
    public void RespectsMinimumLevel()
    {
        using var fx = new Fixture();
        using var logger = fx.Create(new LoggingOptions { MinimumLevel = AppLogLevel.Warn });

        logger.Info("Chat", "这条不应出现");
        logger.Debug("Chat", "这条也不应出现");
        logger.Warn("Chat", "警告应出现");
        logger.Error("Chat", "错误应出现");

        var text = fx.ReadAll();
        Assert.DoesNotContain("这条不应出现", text);
        Assert.DoesNotContain("这条也不应出现", text);
        Assert.Contains("警告应出现", text);
        Assert.Contains("错误应出现", text);
    }

    [Fact]
    public void MinimumLevelCanBeChangedAtRuntime()
    {
        using var fx = new Fixture();
        using var logger = fx.Create(new LoggingOptions { MinimumLevel = AppLogLevel.Error });

        logger.Info("Chat", "级别调整前");
        logger.MinimumLevel = AppLogLevel.Debug;
        logger.Info("Chat", "级别调整后");

        var text = fx.ReadAll();
        Assert.DoesNotContain("级别调整前", text);
        Assert.Contains("级别调整后", text);
    }

    [Fact]
    public void RollsToNewFileOnNewDay()
    {
        using var fx = new Fixture();
        using var logger = fx.Create();

        logger.Info("App", "第一天");
        fx.Now = fx.Now.AddDays(1);
        logger.Info("App", "第二天");

        Assert.Equal(2, fx.LogFiles().Length);
        var text = fx.ReadAll();
        Assert.Contains("第一天", text);
        Assert.Contains("第二天", text);
    }

    [Fact]
    public void RollsToSequencedFileWhenSizeLimitReached()
    {
        using var fx = new Fixture();
        using var logger = fx.Create(new LoggingOptions { MaxFileBytes = 64 * 1024 });

        logger.Info("App", new string('A', 70_000)); // 超过 64 KB，触发序号滚动
        logger.Info("App", "第二条");

        Assert.True(fx.LogFiles().Length >= 2);
        Assert.Contains("第二条", fx.ReadAll());
    }

    [Fact]
    public void ConcurrentWritesAreNotLost()
    {
        using var fx = new Fixture();
        using var logger = fx.Create();

        Parallel.For(0, 100, i => logger.Info("T", "line-" + i));

        var lines = fx.ReadAll().Split('\n')
            .Count(l => l.Contains("line-", StringComparison.Ordinal));
        Assert.Equal(100, lines);
    }

    [Fact]
    public void GetRecentReturnsLastLinesInOrder()
    {
        using var fx = new Fixture();
        using var logger = fx.Create();

        for (var i = 1; i <= 5; i++)
            logger.Info("T", "entry-" + i);

        var recent = logger.GetRecent(2);
        Assert.Equal(2, recent.Count);
        Assert.Contains("entry-4", recent[0]);
        Assert.Contains("entry-5", recent[1]);
    }

    [Fact]
    public void CleanupRemovesExpiredLogFiles()
    {
        using var fx = new Fixture();
        System.IO.Directory.CreateDirectory(fx.Directory);
        var old = Path.Combine(fx.Directory, "app-20200101.log");
        File.WriteAllText(old, "旧日志");

        using var logger = fx.Create(new LoggingOptions { RetentionDays = 14 });
        logger.Info("App", "新日志");

        Assert.False(File.Exists(old));
        Assert.Single(fx.LogFiles());
    }

    [Fact]
    public void NullLoggerNeverWrites()
    {
        var logger = NullAppLogger.Instance;
        Assert.False(logger.IsEnabled(AppLogLevel.Fatal));
        Assert.Empty(logger.GetRecent());
        logger.Error("App", "不会落盘"); // 不抛异常即可
        Assert.Empty(logger.LogDirectory);
    }

    [Fact]
    public void LogResourceKeysAreResolvable()
    {
        Texts.Load();
        foreach (var key in new[]
                 {
                     "log.started", "log.exit", "log.unhandled", "log.tool.failed",
                     "log.index.done", "log.retrieval.embeddingFallback", "log.milvus.connected",
                     "log.chat.sendFailed", "xaml.0079", "xaml.0084", "settings.0144"
                 })
            Assert.True(Texts.Contains(key), key);

        Assert.Equal("检索完成，命中 3 条", Texts.Format("log.retrieval.done", 3));
    }
}
