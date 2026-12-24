using System.IO;
namespace TifEdit.Core;

/// <summary>
/// 開いている1つのファイルの編集状態。
/// 表示中のページだけをメモリに持ち、編集済みで表示していないページは一時ファイルに置く。
/// </summary>
public sealed class EditSession : IDisposable
{
    readonly TempStore _temp = new();
    public TiffFile File { get; }
    public UndoManager History { get; } = new();
    public int CurrentIndex { get; private set; } = -1;
    public PageBuffer? Current { get; private set; }
    bool _currentDirtySinceLoad;
    /// <summary>保存してから変更したページ。</summary>
    public SortedSet<int> ChangedPages { get; } = new();
    public bool HasChanges => ChangedPages.Count > 0;
    public bool Editable => File.Editable;

    public EditSession(TiffFile file) => File = file;

    public PageInfo CurrentInfo => File.Pages[CurrentIndex];

    /// <summary>ページを表示用に読み込む（重いので UI スレッド以外から呼ぶ）。</summary>
    public PageBuffer LoadPage(int index, CancellationToken ct = default)
    {
        if (index == CurrentIndex && Current != null) return Current;
        var buf = ReadPage(index, ct);
        StashCurrent();
        Current = buf;
        CurrentIndex = index;
        _currentDirtySinceLoad = false;
        return buf;
    }

    PageBuffer ReadPage(int index, CancellationToken ct = default)
    {
        if (index == CurrentIndex && Current != null) return Current;
        var p = File.Pages[index];
        if (_temp.Has(index)) return _temp.Get(index, p.Width, p.Height, p.Kind!.Value);
        return File.Decode(index, ct);
    }

    void StashCurrent()
    {
        if (Current != null && _currentDirtySinceLoad) _temp.Put(CurrentIndex, Current);
        _currentDirtySinceLoad = false;
    }

    /// <summary>表示中のページを変更したことを記録する。</summary>
    public void MarkCurrentChanged()
    {
        _currentDirtySinceLoad = true;
        ChangedPages.Add(CurrentIndex);
    }

    /// <summary>
    /// 表示していないページを編集する。edit の中で画素を変え、終わると一時ファイルに戻す。
    /// </summary>
    public void EditPage(int index, Action<PageBuffer> edit)
    {
        if (index == CurrentIndex)
        {
            edit(Current!);
            MarkCurrentChanged();
            return;
        }
        var buf = ReadPage(index);
        edit(buf);
        _temp.Put(index, buf);
        ChangedPages.Add(index);
    }

    /// <summary>元に戻す／やり直し。変更した範囲をページごとに返す。</summary>
    public Dictionary<int, PixelRect> ApplyHistory(bool redo)
    {
        var loaded = new Dictionary<int, PageBuffer>();
        PageBuffer Get(int i)
        {
            if (!loaded.TryGetValue(i, out var b)) loaded[i] = b = ReadPage(i);
            return b;
        }
        var changed = redo ? History.Redo(Get) : History.Undo(Get);
        foreach (var (i, b) in loaded)
        {
            if (i == CurrentIndex) MarkCurrentChanged();
            else { _temp.Put(i, b); ChangedPages.Add(i); }
        }
        return changed;
    }

    /// <summary>保存用に、ページの画素（編集後）を返す。</summary>
    public PageBuffer PageForSave(int index) => ReadPage(index);

    /// <summary>保存が終わったあとの片付け。上書き後は元に戻せない。</summary>
    public void AfterSaved()
    {
        _temp.Clear();
        ChangedPages.Clear();
        History.Clear();
        _currentDirtySinceLoad = false;
    }

    public void Dispose()
    {
        _temp.Dispose();
        File.Dispose();
        Current = null;
    }
}
