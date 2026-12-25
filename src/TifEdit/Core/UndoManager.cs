using System.IO;
namespace TifEdit.Core;

/// <summary>
/// 元に戻す／やり直し。ページを256×256のタイルに分け、変更したタイルの変更前の画素だけを記録する。
/// </summary>
public sealed class UndoManager
{
    public const int Tile = 256;

    internal sealed class Patch
    {
        public required PixelRect Rect;
        public required byte[] Pixels; // 適用すると入れ替わる（undo⇔redo）
    }

    public sealed class Entry
    {
        public string Label = "";
        internal readonly Dictionary<int, List<Patch>> Pages = new();
        /// <summary>ページの種類を変えた（白黒→カラー）ときの、入れ替え用のバッファ。</summary>
        internal readonly Dictionary<int, PageBuffer> Swaps = new();
        public IEnumerable<int> PageIndexes => Pages.Keys.Union(Swaps.Keys).OrderBy(p => p);
        public long Bytes => Pages.Values.SelectMany(l => l).Sum(p => (long)p.Pixels.Length) + Swaps.Values.Sum(b => (long)b.Data.Length);
    }

    /// <summary>記録中の1操作。Touch で変更予定の範囲を先に知らせる。</summary>
    public sealed class Recorder
    {
        readonly Entry _entry;
        readonly Dictionary<int, HashSet<(int, int)>> _saved = new();
        internal Recorder(Entry e) => _entry = e;
        public Entry Entry => _entry;

        public void Touch(int page, PageBuffer buf, PixelRect r)
        {
            r = r.Intersect(buf.Bounds);
            if (r.IsEmpty) return;
            if (!_saved.TryGetValue(page, out var set)) _saved[page] = set = new();
            if (!_entry.Pages.TryGetValue(page, out var list)) _entry.Pages[page] = list = new();
            for (int ty = r.Y / Tile; ty <= (r.Bottom - 1) / Tile; ty++)
                for (int tx = r.X / Tile; tx <= (r.Right - 1) / Tile; tx++)
                {
                    if (!set.Add((tx, ty))) continue;
                    var tr = new PixelRect(tx * Tile, ty * Tile, Tile, Tile).Intersect(buf.Bounds);
                    list.Add(new Patch { Rect = tr, Pixels = buf.CopyRect(tr) });
                }
        }

        /// <summary>ページを別の種類のバッファに置き換えたことを記録する。置き換え後の Touch より前に呼ぶ。</summary>
        public void Swapped(int page, PageBuffer before)
        {
            if (_entry.Pages.ContainsKey(page) || _entry.Swaps.ContainsKey(page))
                throw new InvalidOperationException("種類の変更は、そのページを変える前に記録してください。");
            _entry.Swaps[page] = before;
        }

        public bool HasChanges => _entry.Pages.Count > 0 || _entry.Swaps.Count > 0;
    }

    readonly List<Entry> _undo = new();
    readonly List<Entry> _redo = new();
    const long MaxBytes = 512L * 1024 * 1024;

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public Entry? PeekUndo => _undo.Count > 0 ? _undo[^1] : null;
    public Entry? PeekRedo => _redo.Count > 0 ? _redo[^1] : null;

    public Recorder Begin(string label) => new(new Entry { Label = label });

    public void Commit(Recorder rec)
    {
        if (!rec.HasChanges) return;
        _undo.Add(rec.Entry);
        _redo.Clear();
        // 古い履歴から捨てて、記録の合計を上限内に収める
        long total = _undo.Sum(e => e.Bytes);
        while (total > MaxBytes && _undo.Count > 1)
        {
            total -= _undo[0].Bytes;
            _undo.RemoveAt(0);
        }
    }

    /// <summary>
    /// getBuffer でページの画素を受け取り、記録を当てる。種類を変えたページは replace で置き換える。
    /// 変更した範囲をページごとに返す。
    /// </summary>
    public Dictionary<int, PixelRect> Undo(Func<int, PageBuffer> getBuffer, Action<int, PageBuffer> replace) => Apply(_undo, _redo, getBuffer, replace, undo: true);
    public Dictionary<int, PixelRect> Redo(Func<int, PageBuffer> getBuffer, Action<int, PageBuffer> replace) => Apply(_redo, _undo, getBuffer, replace, undo: false);

    static Dictionary<int, PixelRect> Apply(List<Entry> from, List<Entry> to, Func<int, PageBuffer> getBuffer, Action<int, PageBuffer> replace, bool undo)
    {
        var e = from[^1];
        from.RemoveAt(from.Count - 1);
        var changed = new Dictionary<int, PixelRect>();

        void Swap(int page)
        {
            if (!e.Swaps.TryGetValue(page, out var other)) return;
            e.Swaps[page] = getBuffer(page);
            replace(page, other);
            changed[page] = other.Bounds;
        }

        foreach (var page in e.PageIndexes)
        {
            // 記録した順（種類の変更→画素の変更）の逆で戻し、同じ順でやり直す
            if (!undo) Swap(page);
            if (e.Pages.TryGetValue(page, out var patches))
            {
                var buf = getBuffer(page);
                var area = default(PixelRect);
                foreach (var p in patches)
                {
                    var current = buf.CopyRect(p.Rect);
                    buf.PasteRect(p.Rect, p.Pixels);
                    p.Pixels = current;
                    area = area.Union(p.Rect);
                }
                changed[page] = changed.TryGetValue(page, out var a0) ? a0.Union(area) : area;
            }
            if (undo) Swap(page);
        }
        to.Add(e);
        return changed;
    }

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
    }
}
