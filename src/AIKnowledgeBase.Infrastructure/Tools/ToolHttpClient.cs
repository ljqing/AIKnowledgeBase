namespace AIKnowledgeBase.Infrastructure.Tools;

using System.Net;

/// <summary>
/// 工具共用的轻量 HTTP 客户端工厂。环境变量存在代理时显式透传
/// （与无头浏览器搜索保持一致），普通用户无代理变量时走系统默认直连。
/// </summary>
internal static class ToolHttpClient
{
    public static HttpClient Create(TimeSpan? timeout = null)
    {
        var handler = new HttpClientHandler { UseProxy = true };
        var proxy = Environment.GetEnvironmentVariable("HTTPS_PROXY")
                    ?? Environment.GetEnvironmentVariable("https_proxy")
                    ?? Environment.GetEnvironmentVariable("HTTP_PROXY")
                    ?? Environment.GetEnvironmentVariable("http_proxy");
        if (!string.IsNullOrWhiteSpace(proxy))
            handler.Proxy = new WebProxy(proxy);

        return new HttpClient(handler)
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(10)
        };
    }
}
