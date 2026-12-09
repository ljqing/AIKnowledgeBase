namespace AIKnowledgeBase.Infrastructure.AI;

using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using AIKnowledgeBase.Core;

/// <summary>
/// sqlite-vec loadable 扩展的跨平台定位与加载。
/// 优先使用显式配置路径，其次按当前 RID 在 runtimes/{rid}/native/ 下查找，
/// 最后尝试输出目录根与开发期源码目录。加载失败不抛异常，由调用方降级。
/// </summary>
public static class SqliteVecLoader
{
    public const string ExtensionVersion = "v0.1.9";

    /// <summary>尝试加载扩展；返回是否成功，错误信息通过 error 输出。</summary>
    public static bool TryLoad(SqliteConnection connection, string? explicitPath, out string? error)
    {
        var candidates = BuildCandidates(explicitPath);
        string? lastError = null;

        foreach (var path in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(path))
            {
                lastError = Texts.Format("sqlitevecloader.0234", path);
                continue;
            }

            try
            {
                connection.LoadExtension(path);
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT vec_version();";
                var version = cmd.ExecuteScalar() as string;
                if (string.IsNullOrWhiteSpace(version))
                    throw new InvalidOperationException(Texts.Get("sqlitevecloader.0235"));

                error = null;
                return true;
            }
            catch (Exception ex)
            {
                lastError = Texts.Format("sqlitevecloader.0236", path, ex.Message);
            }
        }

        error = lastError ?? Texts.Get("sqlitevecloader.0237");
        return false;
    }

    /// <summary>当前平台对应的 .NET RID。</summary>
    public static string CurrentRid
    {
        get
        {
            var arch = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => "arm64",
                Architecture.Arm => "arm",
                Architecture.X86 => "x86",
                _ => "x64"
            };

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return $"win-{arch}";
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return $"osx-{arch}";
            return $"linux-{arch}";
        }
    }

    private static string FileName
    {
        get
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return "vec0.dll";
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return "vec0.dylib";
            return "vec0.so";
        }
    }

    private static IEnumerable<string> BuildCandidates(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            yield return Path.GetFullPath(explicitPath);

        var envPath = Environment.GetEnvironmentVariable("AIKB_SQLITE_VEC_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
            yield return Path.GetFullPath(envPath);

        var rid = CurrentRid;
        var file = FileName;
        var baseDir = AppContext.BaseDirectory;

        yield return Path.Combine(baseDir, "runtimes", rid, "native", file);
        yield return Path.Combine(baseDir, file);
        yield return Path.Combine(baseDir, "..", "runtimes", rid, "native", file);
        yield return Path.Combine(baseDir, "..", "..", "runtimes", rid, "native", file);

        // 开发期：从 bin/Debug/net8.0 回溯到源码项目的 runtimes 目录
        var dir = new DirectoryInfo(baseDir);
        for (var i = 0; i < 6 && dir is not null; i++, dir = dir.Parent)
        {
            yield return Path.Combine(dir.FullName, "src", "AIKnowledgeBase.Infrastructure",
                "runtimes", rid, "native", file);
        }
    }
}
