using System.IO;
using System.IO.Compression;

namespace TifEdit.Core;

/// <summary>
/// 作業用の一時ファイル。%LOCALAPPDATA%\TifEdit\work\&lt;起動ごとのフォルダ&gt; に置く。
/// 終了時に削除し、異常終了で残ったものは次回起動時に削除する。
/// </summary>
public sealed class TempStore : IDisposable
{
    static readonly string WorkRoot = Path.Combine(AppPaths.Root, "work");
    static readonly string PendingFile = Path.Combine(AppPaths.Root, "pending-temp.txt");

    readonly string _dir;
    readonly FileStream _lock;

    public TempStore()
    {
        _dir = Path.Combine(WorkRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        // 使用中の印。起動中の他のウィンドウのフォルダは、削除の対象にならない
        _lock = new FileStream(Path.Combine(_dir, ".lock"), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    /// <summary>前回までに残った一時ファイルを削除する（起動時に1回）。</summary>
    public static void CleanupLeftovers()
    {
        try
        {
            if (Directory.Exists(WorkRoot))
                foreach (var d in Directory.GetDirectories(WorkRoot))
                {
                    try { Directory.Delete(d, true); } catch { /* 使用中のものは残す */ }
                }
        }
        catch (Exception ex) { Log.Warn("一時フォルダの削除に失敗: " + ex.Message); }

        // 保存中に止まったとき、保存先フォルダに残った一時ファイル
        try
        {
            if (!File.Exists(PendingFile)) return;
            var remain = new List<string>();
            foreach (var p in File.ReadAllLines(PendingFile).Where(l => l.Length > 0).Distinct())
            {
                try { if (File.Exists(p)) File.Delete(p); }
                catch { remain.Add(p); }
            }
            if (remain.Count == 0) File.Delete(PendingFile);
            else File.WriteAllLines(PendingFile, remain);
        }
        catch (Exception ex) { Log.Warn("保存用一時ファイルの削除に失敗: " + ex.Message); }
    }

    public static void RegisterPending(string path)
    {
        lock (typeof(TempStore))
        {
            Directory.CreateDirectory(AppPaths.Root);
            File.AppendAllLines(PendingFile, new[] { path });
        }
    }

    public static void UnregisterPending(string path)
    {
        lock (typeof(TempStore))
        {
            try
            {
                if (!File.Exists(PendingFile)) return;
                var rest = File.ReadAllLines(PendingFile).Where(l => l.Length > 0 && !string.Equals(l, path, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (rest.Length == 0) File.Delete(PendingFile); else File.WriteAllLines(PendingFile, rest);
            }
            catch { }
        }
    }

    // ---- 編集済みで、表示していないページの置き場所

    readonly HashSet<int> _pages = new();

    string PagePath(int i) => Path.Combine(_dir, $"p{i}.bin");

    public bool Has(int page) => _pages.Contains(page);

    public void Put(int page, PageBuffer buf)
    {
        using (var fs = new FileStream(PagePath(page), FileMode.Create, FileAccess.Write, FileShare.None))
        using (var z = new ZLibStream(fs, CompressionLevel.Fastest))
            z.Write(buf.Data, 0, buf.Data.Length);
        _pages.Add(page);
    }

    public PageBuffer Get(int page, int width, int height, PixelKind kind)
    {
        var buf = new PageBuffer(width, height, kind);
        using var fs = new FileStream(PagePath(page), FileMode.Open, FileAccess.Read, FileShare.Read);
        using var z = new ZLibStream(fs, CompressionMode.Decompress);
        z.ReadExactly(buf.Data);
        return buf;
    }

    public void Clear()
    {
        foreach (var p in _pages)
            try { File.Delete(PagePath(p)); } catch { }
        _pages.Clear();
    }

    public void Dispose()
    {
        Clear();
        _lock.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }
}
