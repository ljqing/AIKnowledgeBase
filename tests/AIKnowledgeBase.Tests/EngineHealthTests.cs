namespace AIKnowledgeBase.Tests;

using AIKnowledgeBase.Core;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using AIKnowledgeBase.Infrastructure.AI;
using Xunit;

/// <summary>
/// 引擎健康状态与故障转移策略回归：本地挂→切在线、在线挂→切回本地、两侧都挂→对话不可用。
/// </summary>
public class EngineHealthTests
{
    private static EngineHealthService.Probe Ok() =>
        _ => Task.FromResult<(bool Ok, EngineFailure? Error)>((true, null));

    private static EngineHealthService.Probe Fail(string key) =>
        _ => Task.FromResult<(bool Ok, EngineFailure? Error)>((false, new EngineFailure(key)));

    [Fact]
    public void BothAvailable_KeepsCurrentEngine()
    {
        var report = new EngineHealthReport(true, true, null, null);
        Assert.True(EngineFailoverPolicy.IsUsable(report, EngineKind.Local));
        Assert.True(EngineFailoverPolicy.IsUsable(report, EngineKind.Online));
        Assert.Null(EngineFailoverPolicy.Decide(report, EngineKind.Local));
        Assert.Equal(EngineKind.Local, EngineFailoverPolicy.Resolve(report, EngineKind.Local));
        Assert.True(EngineFailoverPolicy.HasAnyUsable(report));
    }

    [Fact]
    public void LocalDown_SwitchesToOnline()
    {
        var report = new EngineHealthReport(false, true, new EngineFailure("engine.connectFailed"), null);
        Assert.False(EngineFailoverPolicy.IsUsable(report, EngineKind.Local));
        Assert.Equal(EngineKind.Online, EngineFailoverPolicy.Decide(report, EngineKind.Local));
        Assert.Equal(EngineKind.Online, EngineFailoverPolicy.Resolve(report, EngineKind.Local));
        Assert.Null(EngineFailoverPolicy.Decide(report, EngineKind.Online));
        Assert.True(EngineFailoverPolicy.HasAnyUsable(report));
    }

    [Fact]
    public void OnlineDown_SwitchesBackToLocal()
    {
        var report = new EngineHealthReport(true, false, null, new EngineFailure("engine.onlineNotConfigured"));
        Assert.Equal(EngineKind.Local, EngineFailoverPolicy.Decide(report, EngineKind.Online));
        Assert.Equal(EngineKind.Local, EngineFailoverPolicy.Resolve(report, EngineKind.Online));
        Assert.Null(EngineFailoverPolicy.Decide(report, EngineKind.Local));
    }

    [Fact]
    public void BothDown_ChatIsUnavailable()
    {
        var report = new EngineHealthReport(false, false,
            new EngineFailure("engine.timeout"), new EngineFailure("engine.onlineNotConfigured"));
        Assert.Null(EngineFailoverPolicy.Decide(report, EngineKind.Local));
        Assert.Null(EngineFailoverPolicy.Decide(report, EngineKind.Online));
        Assert.False(EngineFailoverPolicy.HasAnyUsable(report));
        Assert.False(EngineFailoverPolicy.IsUsable(report, EngineKind.Local));
        Assert.False(EngineFailoverPolicy.IsUsable(report, EngineKind.Online));
    }

    [Fact]
    public async Task CheckAsync_ReportsBothProbeResults()
    {
        var service = new EngineHealthService(Ok(), Fail("engine.onlineNotConfigured"));

        var report = await service.CheckAsync(CancellationToken.None);

        Assert.True(report.LocalAvailable);
        Assert.False(report.OnlineAvailable);
        Assert.Null(report.LocalError);
        Assert.Equal("engine.onlineNotConfigured", report.OnlineError?.Key);
    }

    [Fact]
    public void EngineFailure_TextFollowsCurrentCulture()
    {
        var failure = new EngineFailure("engine.timeout");

        Texts.SetCulture("zh-CN");
        Assert.Equal(Texts.Get("engine.timeout"), failure.Text);

        Texts.SetCulture("en-US");
        Assert.NotEqual(Texts.GetIn("zh-CN", "engine.timeout"), failure.Text);

        Texts.SetCulture("zh-CN");
    }

    [Fact]
    public async Task CheckAsync_ProbeThrows_ConvertedToUnavailable()
    {
        var service = new EngineHealthService(Ok(),
            _ => Task.FromException<(bool Ok, EngineFailure? Error)>(new InvalidOperationException("网络炸了")));

        var report = await service.CheckAsync(CancellationToken.None);

        Assert.True(report.LocalAvailable);
        Assert.False(report.OnlineAvailable);
        // 原始异常文本不进入界面（它是操作系统语言，切界面语言后会对不上），统一用资源键
        Assert.Equal("engine.probeFailed", report.OnlineError?.Key);
        Assert.DoesNotContain("网络炸了", report.OnlineError!.Text);
    }

    [Fact]
    public async Task CheckAsync_HttpRequestFails_ReportsConnectFailed()
    {
        var service = new EngineHealthService(Ok(),
            _ => Task.FromException<(bool Ok, EngineFailure? Error)>(
                new HttpRequestException("由于目标计算机积极拒绝，无法连接。")));

        var report = await service.CheckAsync(CancellationToken.None);

        Assert.Equal("engine.connectFailed", report.OnlineError?.Key);
    }

    [Fact]
    public async Task CheckAsync_SlowProbe_TimesOutWithoutThrowing()
    {
        var service = new EngineHealthService(
            async ct =>
            {
                await Task.Delay(System.Threading.Timeout.Infinite, ct);
                return (true, null);
            },
            Ok(),
            timeoutMs: 60);

        var report = await service.CheckAsync(CancellationToken.None);

        Assert.False(report.LocalAvailable);
        Assert.True(report.OnlineAvailable);
        Assert.Equal("engine.timeout", report.LocalError?.Key);
    }
}