using System.IO;
namespace TifEdit.Core;

public sealed class SaveException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// 保存の手順：同じフォルダの一時ファイルに全ページを書き出す → 確認 → 目的のファイルと置き換える。
/// 他の人が使用中・変更済みのファイルには上書きしない。
/// </summary>
public static class Saver
{
    public static void Save(EditSession s, string target, SaveOptions opt, Action<int>? progress, CancellationToken ct)
    {
        var file = s.File;
        bool overwriteOriginal = string.Equals(Path.GetFullPath(target), Path.GetFullPath(file.Path), StringComparison.OrdinalIgnoreCase);

        if (overwriteOriginal)
        {
            var fi = new FileInfo(file.Path);
            if (!fi.Exists) throw new SaveException("元のファイルが見つかりません。移動か削除された可能性があります。「別名で保存」で保存してください。");
            if (fi.LastWriteTimeUtc != file.OpenedWriteTimeUtc || fi.Length != file.OpenedLength)
                throw new SaveException("開いたあとに、他の人がこのファイルを変更しています。上書きすると相手の変更が消えるため、「別名で保存」で保存してください。");
            if (fi.IsReadOnly) throw new SaveException("このファイルは読み取り専用のため、上書きできません。");
        }
        else if (File.Exists(target) && IsLocked(target))
            throw new SaveException("保存先のファイルは他の人が使用中です。閉じてもらってから保存するか、別の名前にしてください。");

        string dir = Path.GetDirectoryName(Path.GetFullPath(target))!;
        string tmp = Path.Combine(dir, $"~{Path.GetFileNameWithoutExtension(target)}.{Guid.NewGuid():N}.tifedit-tmp");
        TempStore.RegisterPending(tmp);
        try
        {
            try
            {
                file.WriteAll(tmp, opt, i => s.PageForSave(i), progress, ct, s.InfoOf);
                try { File.SetAttributes(tmp, File.GetAttributes(tmp) | FileAttributes.Hidden); } catch { }
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new SaveException("保存先のフォルダに書き込む権限がありません。", ex);
            }
            catch (IOException ex) when (ex is not FileNotFoundException)
            {
                throw new SaveException("保存できませんでした。ディスクの空きや、共有フォルダへの接続を確かめてください。", ex);
            }

            // 書き出したファイルを開いて、全ページがそろっているか確かめる
            using (var check = TiffFile.Open(tmp))
                if (check.Pages.Count != file.Pages.Count)
                    throw new SaveException("保存したファイルの確認で、ページ数が合いませんでした。元のファイルは変えていません。");

            ct.ThrowIfCancellationRequested();

            if (overwriteOriginal)
            {
                file.ReleaseHandle();
                try
                {
                    if (IsLocked(target))
                        throw new SaveException("このファイルは他の人が使用中のため、上書きできません。閉じてもらってから保存するか、「別名で保存」で保存してください。");
                    Replace(tmp, target);
                }
                finally
                {
                    // 置き換えに成功しても失敗しても、目的のファイルを開き直す
                    try { file.Reopen(file.Path); }
                    catch (Exception ex) { Log.Error("保存後の再読み込みに失敗", ex); }
                }
            }
            else
            {
                Replace(tmp, target);
                file.Reopen(target);
            }
            TempStore.UnregisterPending(tmp);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                try { File.Delete(tmp); TempStore.UnregisterPending(tmp); } catch { }
            }
        }
        s.AfterSaved();
    }

    static void Replace(string tmp, string target)
    {
        try
        {
            if (File.Exists(target))
            {
                var attr = File.GetAttributes(target);
                File.Replace(tmp, target, null, ignoreMetadataErrors: true);
                try { File.SetAttributes(target, attr & ~FileAttributes.Hidden); } catch { }
            }
            else
            {
                File.Move(tmp, target);
                File.SetAttributes(target, File.GetAttributes(target) & ~FileAttributes.Hidden);
            }
        }
        catch (IOException ex) when (IsSharingViolation(ex))
        {
            throw new SaveException("このファイルは他の人が使用中のため、上書きできません。閉じてもらってから保存するか、「別名で保存」で保存してください。", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new SaveException("このファイルを上書きする権限がありません。", ex);
        }
    }

    /// <summary>他のプログラムが開いているか（排他で開けるか試す）。</summary>
    public static bool IsLocked(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException ex) when (IsSharingViolation(ex)) { return true; }
        catch (UnauthorizedAccessException) { return false; }
    }

    static bool IsSharingViolation(IOException ex)
    {
        int code = ex.HResult & 0xFFFF;
        return code is 32 or 33; // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION
    }
}
