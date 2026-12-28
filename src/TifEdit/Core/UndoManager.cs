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
        /// <summary>実際に変えた範囲（タイルに広げる前）。後から一部だけ取り出すときに使う。</summary>
        internal readonly Dictionary<int, List<PixelRect>> Areas = new();
        /// <summary>回転（右回りに 90°×回数）。元に戻すときは逆に回すだけなので、画素は記録しない。</summary>
        internal readonly Dictionary<int, int> Turns = new();
        public IReadOnlyDictionary<int, int> TurnsByPage => Turns;
        public IEnumerable<int> PageIndexes => Pages.Keys.Union(Swaps.Keys).Union(Turns.Keys).OrderBy(p => p);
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
            if (!_entry.Areas.TryGetValue(page, out var areas)) _entry.Areas[page] = areas = new();
            areas.Add(r);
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

        /// <summary>ページを回したことを記録する（回転は他の変更と別の操作にする）。</summary>
        public void Turned(int page, int turns)
        {
            if (_entry.Pages.ContainsKey(page) || _entry.Swaps.ContainsKey(page))
                throw new InvalidOperationException("回転は、他の変更と別の操作として記録してください。");
            _entry.Turns[page] = (_entry.Turns.GetValueOrDefault(page) + turns) % 4;
        }

        public bool HasChanges => _entry.Pages.Count > 0 || _entry.Swaps.Count > 0 || _entry.Turns.Count > 0;

        /// <summary>まだ確定していないこの記録の変更を取り消す（画素を記録前に戻す）。戻した範囲を返す。</summary>
        public PixelRect Revert(int page, PageBuffer buf)
        {
            if (_entry.Swaps.ContainsKey(page)) throw new InvalidOperationException("種類を変えた記録は取り消せません。");
            var area = default(PixelRect);
            if (_entry.Pages.TryGetValue(page, out var list))
                foreach (var p in list) { buf.PasteRect(p.Rect, p.Pixels); area = area.Union(p.Rect); }
            return area;
        }
    }

    readonly List<Entry> _undo = new();
    readonly List<Entry> _redo = new();
    const long MaxBytes = 512L * 1024 * 1024;

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public Entry? PeekUndo => _undo.Count > 0 ? _undo[^1] : null;
    public Entry? PeekRedo => _redo.Count > 0 ? _redo[^1] : null;

    /// <summary>元に戻せる状態にある（取り消されていない・捨てられていない）操作か。</summary>
    public bool IsApplied(Entry e) => _undo.Contains(e);
    /// <summary>新しい操作ほど大きい番号。元に戻せる状態でなければ -1。</summary>
    public int IndexOf(Entry e) => _undo.IndexOf(e);

    /// <summary>
    /// e より後の操作が、e で変えた範囲（page）に手を加えたか。
    /// 元に戻せない状態の e も true（取り出せない）。種類の変更（白黒→カラー）だけなら見た目は変わらないので数えない。
    /// </summary>
    public bool ChangedAfter(Entry e, int page)
    {
        int i = _undo.IndexOf(e);
        if (i < 0) return true;
        if (!e.Areas.TryGetValue(page, out var mine)) return false;
        for (int j = i + 1; j < _undo.Count; j++)
            if (_undo[j].Turns.ContainsKey(page)) return true;   // 回したあとは位置が変わる
            else if (_undo[j].Areas.TryGetValue(page, out var later) && later.Any(a => mine.Any(m => !a.Intersect(m).IsEmpty)))
                return true;
        return false;
    }

    /// <summary>e より後に、そのページを回したか（回すと、e で書いた位置はもう合わない）。</summary>
    public bool TurnedAfter(Entry e, int page)
    {
        int i = _undo.IndexOf(e);
        if (i < 0) return true;
        for (int j = i + 1; j < _undo.Count; j++)
            if (_undo[j].Turns.ContainsKey(page)) return true;
        return false;
    }

    /// <summary>
    /// e で変えた範囲だけを、e の前の画素に戻す（rec に記録する）。ChangedAfter が false のときだけ使う。
    /// その後にページがカラーになっていれば、色を合わせて戻す。戻した範囲を返す。
    /// </summary>
    public PixelRect RestoreBefore(Entry e, int page, PageBuffer buf, Recorder rec)
    {
        var done = default(PixelRect);
        if (!e.Pages.TryGetValue(page, out var patches) || !e.Areas.TryGetValue(page, out var areas)) return done;
        foreach (var p in patches)
        {
            int srcBpp = p.Pixels.Length / (p.Rect.Width * p.Rect.Height);
            foreach (var a in areas)
            {
                var sub = p.Rect.Intersect(a).Intersect(buf.Bounds);
                if (sub.IsEmpty) continue;
                rec.Touch(page, buf, sub);
                var px = new byte[sub.Width * sub.Height * buf.Bpp];
                for (int y = 0; y < sub.Height; y++)
                {
                    int si = ((sub.Y - p.Rect.Y + y) * p.Rect.Width + (sub.X - p.Rect.X)) * srcBpp;
                    int di = y * sub.Width * buf.Bpp;
                    for (int x = 0; x < sub.Width; x++, si += srcBpp, di += buf.Bpp)
                    {
                        if (srcBpp == buf.Bpp) { for (int c = 0; c < srcBpp; c++) px[di + c] = p.Pixels[si + c]; }
                        else if (srcBpp == 1) { px[di] = px[di + 1] = px[di + 2] = p.Pixels[si]; }
                        else
                        {
                            int l = (p.Pixels[si] * 299 + p.Pixels[si + 1] * 587 + p.Pixels[si + 2] * 114 + 500) / 1000;
                            px[di] = buf.Kind == PixelKind.Bilevel ? (byte)(l < 128 ? 0 : 255) : (byte)l;
                        }
                    }
                }
                buf.PasteRect(sub, px);
                done = done.Union(sub);
            }
        }
        return done;
    }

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
            if (e.Turns.TryGetValue(page, out int t))
            {
                var rotated = getBuffer(page).Rotate(undo ? -t : t);
                replace(page, rotated);
                changed[page] = rotated.Bounds;
                continue;
            }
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
