namespace AIKnowledgeBase.Infrastructure.Tools;

using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using AIKnowledgeBase.Core.Abstractions;
using AIKnowledgeBase.Core.Models;
using Microsoft.Playwright;
using AIKnowledgeBase.Core;

/// <summary>
/// 无头浏览器搜索工具：供 Agent 通过 Action: web_search(关键词) 调用。
/// 复用目标机器已安装的 Chrome/Edge（Playwright Channel），不下载浏览器内核；
/// 打开 Bing 结果页提取标题/链接/摘要作为 Observation。
/// 浏览器不可用或搜索失败时返回可读错误文本，不抛异常打断 Agent 循环。
/// </summary>
public sealed class WebSearchTool : IAsyncDisposable, IAgentTool
{
    public string Name => "web_search";

    public string PromptLine(bool direct) =>
        Texts.Get("websearch.0354") +
        Texts.Get("websearch.0355");

    public ToolDefinition GetDefinition(bool direct) => new()
    {
        Name = Name,
        Description = Texts.Get("tooldesc.websearch"),
        ParametersJson = """
            {"type":"object","properties":{"query":{"type":"string","description":"Web search keywords or question"}},"required":["query"]}
            """
    };

    public string NormalizeArguments(string argumentsJson)
        => ToolArguments.ExtractText(argumentsJson, "query", "q", "question", "keyword", "keywords", "input");

    public bool IsEnabled(AgentRequest request) => request.UseWebSearch;

    public string StatusText(string input) => Texts.Format("websearch.0356", input);

    async Task<ToolExecutionResult> IAgentTool.ExecuteAsync(
        string input, AgentRequest request, CancellationToken ct)
        => new() { Observation = await ExecuteAsync(input, ct) };

    private readonly string _channel;
    private readonly int _maxResults;
    private readonly int _timeoutMs;
    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>channel: chrome / msedge / chromium；maxResults 默认 5；timeoutMs 默认 20000。</summary>
    public WebSearchTool(string channel = "chrome", int maxResults = 5, int timeoutMs = 20000)
    {
        _channel = string.IsNullOrWhiteSpace(channel) ? "chrome" : channel;
        _maxResults = Math.Clamp(maxResults, 1, 10);
        _timeoutMs = timeoutMs > 0 ? timeoutMs : 20000;
    }

    /// <summary>执行搜索，返回可直接作为 Observation 的文本。</summary>
    public async Task<string> ExecuteAsync(string query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Texts.Get("websearch.0357");

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureBrowser();
            if (_browser is null)
                return Texts.Format("websearch.0358", _channel);

            var context = await _browser.NewContextAsync(new BrowserNewContextOptions
            {
                UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
                            "(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36",
                Locale = "zh-CN",
                ViewportSize = new ViewportSize { Width = 1280, Height = 900 }
            }).ConfigureAwait(false);

            await using (context.ConfigureAwait(false))
            {
                var page = await context.NewPageAsync().ConfigureAwait(false);
                var url = "https://www.bing.com/search?q=" + Uri.EscapeDataString(query.Trim());
                try
                {
                    await page.GotoAsync(url, new PageGotoOptions
                    {
                        WaitUntil = WaitUntilState.DOMContentLoaded,
                        Timeout = _timeoutMs
                    }).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    return Texts.Format("websearch.0359", query.Trim(), _timeoutMs);
                }

                // 等待结果容器出现，但不因个别页面结构变化而失败
                try
                {
                    await page.WaitForSelectorAsync("li.b_algo", new PageWaitForSelectorOptions
                    {
                        Timeout = Math.Min(6000, _timeoutMs)
                    }).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // 可能没有结果或页面结构变化，继续尝试解析
                }

                const string extractJs = """
                    () => {
                        const nodes = Array.from(document.querySelectorAll('li.b_algo')).slice(0, 20);
                        return nodes.map(li => {
                            const a = li.querySelector('h2 a');
                            const cap = li.querySelector('.b_caption p') || li.querySelector('p');
                            return {
                                title: a ? (a.innerText || a.textContent || '').trim() : '',
                                url: a ? a.getAttribute('href') || '' : '',
                                snippet: cap ? (cap.innerText || cap.textContent || '').trim() : ''
                            };
                        }).filter(x => x.title && x.url);
                    }
                    """;
                var items = await page.EvaluateAsync<WebResult[]>(extractJs).ConfigureAwait(false);

                if (items is null || items.Length == 0)
                    return Texts.Format("websearch.0360", query.Trim());

                var sb = new StringBuilder();
                sb.AppendLine(Texts.Format("websearch.0361", query.Trim()));
                var count = 0;
                foreach (var item in items)
                {
                    if (count >= _maxResults) break;
                    var snippet = Trim(StripTags(item.Snippet), 400);
                    sb.AppendLine($"{count + 1}. {Trim(item.Title, 160)}");
                    sb.AppendLine(Texts.Format("websearch.0362", item.Url));
                    if (snippet.Length > 0)
                        sb.AppendLine(Texts.Format("websearch.0363", snippet));
                    count++;
                }
                return sb.ToString().TrimEnd();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Texts.Get("websearch.0364");
        }
        catch (PlaywrightException ex)
        {
            return Texts.Format("websearch.0365", ex.Message);
        }
        catch (Exception ex)
        {
            return Texts.Format("websearch.0366", ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void EnsureBrowser()
    {
        if (_browser is { IsConnected: true }) return;

        try
        {
            _playwright ??= Microsoft.Playwright.Playwright.CreateAsync()
                .GetAwaiter().GetResult();

            var options = new BrowserTypeLaunchOptions
            {
                Channel = _channel,
                Headless = true,
                Timeout = _timeoutMs,
                Args = new[] { "--disable-blink-features=AutomationControlled" }
            };

            // 环境配置了代理时透传给浏览器（curl 能通但浏览器默认不走系统代理）。
            // 普通用户机器未设置这些变量时保持直连，行为不变。
            var proxyServer = Environment.GetEnvironmentVariable("HTTPS_PROXY")
                              ?? Environment.GetEnvironmentVariable("https_proxy")
                              ?? Environment.GetEnvironmentVariable("HTTP_PROXY")
                              ?? Environment.GetEnvironmentVariable("http_proxy");
            if (!string.IsNullOrWhiteSpace(proxyServer))
            {
                options.Proxy = new Proxy { Server = proxyServer };
            }

            _browser = _playwright.Chromium.LaunchAsync(options).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            _browser = null;
        }
    }

    private static string StripTags(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return Regex.Replace(text, "<[^>]+>", " ").Replace("&nbsp;", " ").Trim();
    }

    private static string Trim(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var t = text.Trim();
        return t.Length <= max ? t : t[..max] + "…";
    }

    public async ValueTask DisposeAsync()
    {
        if (_browser is not null)
        {
            try { await _browser.CloseAsync().ConfigureAwait(false); }
            catch { /* 关闭失败不影响退出 */ }
        }
        _playwright?.Dispose();
        _gate.Dispose();
    }

    private sealed class WebResult
    {
        public string Title { get; set; } = "";
        public string Url { get; set; } = "";
        public string Snippet { get; set; } = "";
    }
}
