namespace AIKnowledgeBase.Infrastructure.Mcp;

using System.Diagnostics;
using System.Text;

/// <summary>
/// 以子进程方式运行 MCP 服务器（stdio 传输）。
/// stderr 单独异步读走，避免缓冲写满把子进程卡住；退出码与错误输出用于失败诊断。
/// </summary>
public sealed class StdioMcpTransport : IMcpTransport
{
    private readonly Process _process;
    private readonly StreamWriter _input;
    private readonly StreamReader _output;
    private readonly StringBuilder _stderr = new();
    private bool _disposed;

    private StdioMcpTransport(Process process)
    {
        _process = process;
        _input = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false))
        {
            AutoFlush = false
        };
        _output = new StreamReader(process.StandardOutput.BaseStream, new UTF8Encoding(false));

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (_stderr)
            {
                if (_stderr.Length < 4000) _stderr.AppendLine(e.Data);
            }
        };
        process.BeginErrorReadLine();
    }

    /// <summary>启动服务器子进程；失败时抛 <see cref="McpException"/>（含命令原文）。</summary>
    public static StdioMcpTransport Start(string command, string arguments, string? workingDirectory = null)
    {
        var info = new ProcessStartInfo
        {
            FileName = command,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        if (!string.IsNullOrWhiteSpace(workingDirectory))
            info.WorkingDirectory = workingDirectory;
        foreach (var arg in SplitArguments(arguments))
            info.ArgumentList.Add(arg);

        Process process;
        try
        {
            process = Process.Start(info)!;
        }
        catch (Exception ex)
        {
            throw new McpException(
                $"{command} {arguments}".Trim() + " → " + ex.Message, ex);
        }

        return new StdioMcpTransport(process);
    }

    public async Task SendAsync(string line, CancellationToken ct)
    {
        if (_disposed) throw new McpException("transport closed");
        await _input.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
        await _input.FlushAsync(ct).ConfigureAwait(false);
    }

    public async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        if (_disposed) return null;
        try
        {
            return await _output.ReadLineAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
    }

    /// <summary>子进程 stderr 摘要，用于连接失败时给用户看得懂的原因。</summary>
    public string ErrorOutput
    {
        get { lock (_stderr) return _stderr.ToString().Trim(); }
    }

    public bool HasExited
    {
        get { try { return _process.HasExited; } catch { return true; } }
    }

    public int ExitCode
    {
        get { try { return _process.HasExited ? _process.ExitCode : -1; } catch { return -1; } }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { _input.Dispose(); } catch { /* 忽略关闭期异常 */ }
        try { _output.Dispose(); } catch { /* 忽略关闭期异常 */ }

        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
        }
        catch { /* 进程可能已自行退出 */ }
        finally
        {
            _process.Dispose();
        }
    }

    /// <summary>按空格切分参数，双引号内的空格保留（Windows 路径常带空格）。</summary>
    internal static IReadOnlyList<string> SplitArguments(string? arguments)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(arguments)) return result;

        var current = new StringBuilder();
        var inQuotes = false;
        foreach (var ch in arguments)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }
            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }
            current.Append(ch);
        }
        if (current.Length > 0) result.Add(current.ToString());
        return result;
    }
}