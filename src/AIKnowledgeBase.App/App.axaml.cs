using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using AIKnowledgeBase.App.Services;
using AIKnowledgeBase.App.ViewModels;
using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Infrastructure.AI;
using AIKnowledgeBase.Infrastructure.Logging;
using AIKnowledgeBase.Infrastructure.Mcp;
using Microsoft.Extensions.DependencyInjection;

namespace AIKnowledgeBase.App;

public partial class App : Application
{
    private IServiceProvider? _services;
    private IAppLogger _logger = NullAppLogger.Instance;

    public override void Initialize()
    {
        // 必须在 XAML 解析前加载语言偏好，{svc:Text} 绑定才会按用户语言取值
        LocalizationService.Instance.LoadPreference();
        AvaloniaXamlLoader.Load(this);

        AppConfig config;
        try
        {
            config = AppConfig.Load(AppContext.BaseDirectory);
        }
        catch (Exception ex)
        {
            // 配置尚未读出，日志目录只能用默认值，尽力留一条现场再抛出
            TryEmergencyLog(Texts.Format("log.config.failed", ex.Message), ex);
            throw;
        }

        _logger = CreateLogger(config);
        InstallGlobalExceptionHandlers();
        _logger.Info("App", Texts.Get("log.started"));

        ThemeService.Apply(this, config.Theme);
        _services = ServiceRegistration.Build(config, _logger);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Exit += (_, _) =>
            {
                // MCP 服务器是子进程，退出时主动收掉，避免留下孤儿进程
                try
                {
                    _services?.GetService<McpRuntime>()?
                        .DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
                }
                catch
                {
                    // 关闭期异常不影响退出流程
                }
                _logger.Info("App", Texts.Get("log.exit"));
                _logger.Flush();
            };

            try
            {
                desktop.MainWindow = new MainWindow
                {
                    DataContext = _services!.GetRequiredService<MainWindowViewModel>()
                };
            }
            catch (Exception ex)
            {
                _logger.Fatal("App", Texts.Get("log.mainwindow.failed"), ex);
                _logger.Flush();
                throw;
            }

            // 后台回填历史数据的向量（曾因嵌入服务不可用而缺失），不阻塞首屏
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(3));
                    var backfill = _services?.GetService<VectorBackfillService>();
                    if (backfill is not null)
                        await backfill.RunAsync();
                }
                catch (Exception ex)
                {
                    _logger.Warn("Embedding", Texts.Get("log.embedding.backfillFailed"), ex);
                }
            });
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>日志系统自身初始化失败时降级为空实现，绝不阻止应用启动。</summary>
    private static IAppLogger CreateLogger(AppConfig config)
    {
        try
        {
            return new FileAppLogger(new LoggingOptions
            {
                MinimumLevel = config.LogMinimumLevel,
                Directory = config.LogDirectory,
                RetentionDays = config.LogRetentionDays,
                MaxFileBytes = (long)config.LogMaxFileMb * 1024 * 1024,
                DebugOutput = config.LogDebugOutput
            });
        }
        catch
        {
            return NullAppLogger.Instance;
        }
    }

    private void InstallGlobalExceptionHandlers()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            _logger.Fatal("App", Texts.Get("log.unhandled"), e.ExceptionObject as Exception);
            _logger.Flush();
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            _logger.Error("App", Texts.Get("log.unobserved"), e.Exception);
            e.SetObserved();
        };
    }

    private static void TryEmergencyLog(string message, Exception ex)
    {
        try
        {
            using var emergency = new FileAppLogger(new LoggingOptions { MinimumLevel = AppLogLevel.Fatal });
            emergency.Fatal("App", message, ex);
        }
        catch
        {
            // 连日志都写不出来时只能放弃，不影响原有异常抛出
        }
    }
}
