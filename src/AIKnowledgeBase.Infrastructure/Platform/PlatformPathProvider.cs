namespace AIKnowledgeBase.Infrastructure.Platform;

using System.Runtime.InteropServices;

/// <summary>按平台统一数据、模型、配置目录。</summary>
public static class PlatformPathProvider
{
    public static string AppName => "AIKnowledgeBase";

    public static string DataDirectory
    {
        get
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppName);
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", AppName);
            var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME")
                      ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
            return Path.Combine(xdg, AppName);
        }
    }

    public static string ModelsDirectory => Path.Combine(DataDirectory, "models");

    public static string DatabasePath => Path.Combine(DataDirectory, "knowledge.db");

    public static void EnsureDirectories()
    {
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(ModelsDirectory);
    }
}
