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

    /// <summary>種類を変えたページ（白黒→カラーなど）。保存するまでの間だけ。</summary>
    readonly Dictionary<int, PixelKind> _kinds = new();

    public EditSession(TiffFile file) => File = file;

    public PageInfo CurrentInfo => InfoOf(CurrentIndex);

    /// <summary>回したページ（右回りに 90°×回数）。保存するまでの間だけ。</summary>
    readonly Dictionary<int, int> _turns = new();
    readonly Dictionary<int, PageInfo> _turnedInfo = new();

    /// <summary>今の（回転後の）ページの情報。縦横の画素数と dpi は回転に合わせる。</summary>
    public PageInfo InfoOf(int index)
    {
        if (_turns.GetValueOrDefault(index) % 2 == 0) return File.Pages[index];
        if (!_turnedInfo.TryGetValue(index, out var t)) _turnedInfo[index] = t = File.Pages[index].Turned();
        return t;
    }

    public int TurnsOf(int index) => _turns.GetValueOrDefault(index);
    public IEnumerable<int> TurnedPages => _turns.Where(kv => kv.Value != 0).Select(kv => kv.Key).OrderBy(i => i);

    void AddTurns(int index, int turns)
    {
        int t = ((_turns.GetValueOrDefault(index) + turns) % 4 + 4) % 4;
        if (t == 0) _turns.Remove(index); else _turns[index] = t;
    }

    /// <summary>
    /// ページを右回りに 90°×turns 回す（負なら左回り）。画素そのものを回し、rec に記録する。
    /// 重いので UI スレッド以外から呼ぶ。
    /// </summary>
    public void Rotate(IReadOnlyList<int> pages, int turns, UndoManager.Recorder rec, Action<int>? progress = null, CancellationToken ct = default)
    {
        int done = 0;
        foreach (int i in pages)
        {
            ct.ThrowIfCancellationRequested();
            var rotated = ReadPage(i).Rotate(turns);
            rec.Turned(i, ((turns % 4) + 4) % 4);
            AddTurns(i, turns);
            if (i == CurrentIndex) { Current = rotated; MarkCurrentChanged(); }
            else { _temp.Put(i, rotated); ChangedPages.Add(i); }
            progress?.Invoke(++done);
        }
    }

    /// <summary>今の（編集後の）画素の種類。</summary>
    public PixelKind? KindOf(int index) => _kinds.TryGetValue(index, out var k) ? k : File.Pages[index].Kind;
    public bool KindChanged(int index) => _kinds.ContainsKey(index);
    public IEnumerable<int> KindChangedPages => _kinds.Keys.OrderBy(i => i);

    /// <summary>ページのバッファを置き換える（種類が変わるとき）。</summary>
    void SetBuffer(int index, PageBuffer buf, Dictionary<int, PageBuffer>? loaded = null)
    {
        if (buf.Kind == File.Pages[index].Kind) _kinds.Remove(index); else _kinds[index] = buf.Kind;
        if (loaded != null) loaded[index] = buf;
        if (index == CurrentIndex) Current = buf;
    }

    /// <summary>表示中のページをカラーにする（色を描く前に）。rec に元の画素を記録する。</summary>
    public void ConvertCurrentToRgb(UndoManager.Recorder rec)
    {
        var old = Current!;
        if (old.Kind == PixelKind.Rgb8) return;
        rec.Swapped(CurrentIndex, old);
        SetBuffer(CurrentIndex, old.ToRgb());
        MarkCurrentChanged();
    }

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
        if (_temp.Has(index)) { var q = InfoOf(index); return _temp.Get(index, q.Width, q.Height, KindOf(index)!.Value); }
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
        void Replace(int i, PageBuffer b) => SetBuffer(i, b, loaded);
        var entry = redo ? History.PeekRedo : History.PeekUndo;
        var changed = redo ? History.Redo(Get, Replace) : History.Undo(Get, Replace);
        if (entry != null)
            foreach (var (i, t) in entry.TurnsByPage) AddTurns(i, redo ? t : -t);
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
        _kinds.Clear();
        _turns.Clear();
        _turnedInfo.Clear();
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
