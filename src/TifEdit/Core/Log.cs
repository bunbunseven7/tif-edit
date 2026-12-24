using System.IO;
using System.Text;

namespace TifEdit.Core;

/// <summary>エラーのログ。画像の内容は記録しない。%LOCALAPPDATA%\TifEdit\logs に日ごとのファイル。</summary>
public static class Log
{
    static readonly object Gate = new();
    public static string Dir { get; } = System.IO.Path.Combine(AppPaths.Root, "logs");

    public static void Info(string msg) => Write("INFO", msg);
    public static void Warn(string msg) => Write("WARN", msg);
    public static void Error(string msg, Exception? ex = null) => Write("ERROR", ex == null ? msg : $"{msg}\n{ex}");

    static void Write(string level, string msg)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Dir);
                var file = System.IO.Path.Combine(Dir, $"{DateTime.Now:yyyyMMdd}.log");
                File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level}] v{AppPaths.Version} {msg}\r\n", Encoding.UTF8);
            }
        }
        catch { /* ログが書けなくても動作は続ける */ }
    }

    /// <summary>30日より古いログを消す。</summary>
    public static void Prune()
    {
        try
        {
            if (!Directory.Exists(Dir)) return;
            foreach (var f in Directory.GetFiles(Dir, "*.log"))
                if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-30)) File.Delete(f);
        }
        catch { }
    }
}

public static class AppPaths
{
    public static string Root { get; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TifEdit");

    public static string Version { get; } =
        typeof(AppPaths).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "0.0.0";

    public static string ShortVersion { get; } =
        typeof(AppPaths).Assembly.GetName().Version is { } v ? (v.Build == 0 ? $"{v.Major}.{v.Minor}" : $"{v.Major}.{v.Minor}.{v.Build}") : "0.0";
}
