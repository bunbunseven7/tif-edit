using System.IO;
namespace TifEdit.Core;

public enum SpeckSize { Small, Medium, Large }

/// <summary>
/// 細かい黒い点（汚れ）を探す。
/// 暗い画素のかたまりのうち、大きさが上限以下で、まわりに他の黒い部分が無いものだけを選ぶ
/// （句読点・濁点・iの点など、文字のそばの点は消さない）。
/// </summary>
public static class SpeckDetector
{
    public static double MaxMm(SpeckSize s) => s switch { SpeckSize.Small => 0.3, SpeckSize.Medium => 0.6, _ => 1.2 };

    struct Run { public int X0, X1; } // X1 は含まない

    public static List<PixelRect> Detect(PageBuffer buf, double xDpi, double yDpi, SpeckSize size, PixelRect? region, CancellationToken ct = default)
    {
        int w = buf.Width, h = buf.Height;
        var runs = new List<Run>(1 << 16);
        var rowStart = new int[h + 1];
        var parent = new List<int>(1 << 16);

        int Find(int a)
        {
            while (parent[a] != a) { parent[a] = parent[parent[a]]; a = parent[a]; }
            return a;
        }

        int prevStart = 0, prevEnd = 0;
        for (int y = 0; y < h; y++)
        {
            if ((y & 127) == 0) ct.ThrowIfCancellationRequested();
            rowStart[y] = runs.Count;
            int x = 0;
            int pi = prevStart;
            while (x < w)
            {
                while (x < w && !buf.IsDark(x, y)) x++;
                if (x >= w) break;
                int x0 = x;
                while (x < w && buf.IsDark(x, y)) x++;
                int id = runs.Count;
                runs.Add(new Run { X0 = x0, X1 = x });
                parent.Add(id);
                // 上の行の重なる（斜めも含む）かたまりとつなぐ
                while (pi < prevEnd && runs[pi].X1 < x0) pi++;
                for (int k = pi; k < prevEnd && runs[k].X0 <= x; k++)
                {
                    int a = Find(id), b = Find(k);
                    if (a != b) parent[Math.Max(a, b)] = Math.Min(a, b);
                }
            }
            prevStart = rowStart[y];
            prevEnd = runs.Count;
        }
        rowStart[h] = runs.Count;

        // かたまりごとの外接四角形
        int n = runs.Count;
        var root = new int[n];
        var boxes = new Dictionary<int, (int l, int t, int r, int b)>();
        for (int y = 0; y < h; y++)
            for (int i = rowStart[y]; i < rowStart[y + 1]; i++)
            {
                int rt = Find(i);
                root[i] = rt;
                var run = runs[i];
                if (boxes.TryGetValue(rt, out var bx))
                    boxes[rt] = (Math.Min(bx.l, run.X0), Math.Min(bx.t, y), Math.Max(bx.r, run.X1), Math.Max(bx.b, y + 1));
                else
                    boxes[rt] = (run.X0, y, run.X1, y + 1);
            }

        double maxMm = MaxMm(size);
        int maxW = Math.Max(1, (int)Math.Floor(maxMm / 25.4 * xDpi));
        int maxH = Math.Max(1, (int)Math.Floor(maxMm / 25.4 * yDpi));
        double marginMm = Math.Max(1.5, maxMm * 1.5);
        int mx = (int)Math.Ceiling(marginMm / 25.4 * xDpi);
        int my = (int)Math.Ceiling(marginMm / 25.4 * yDpi);

        var result = new List<PixelRect>();
        foreach (var (rt, b) in boxes)
        {
            if (b.r - b.l > maxW || b.b - b.t > maxH) continue;
            var rect = PixelRect.FromLTRB(b.l, b.t, b.r, b.b);
            if (region is { } reg && reg.Intersect(rect) != rect) continue;

            // まわり（余白 mx, my）に、ほかのかたまりが無いか
            bool isolated = true;
            int yy0 = Math.Max(0, b.t - my), yy1 = Math.Min(h, b.b + my);
            int xl = b.l - mx, xr = b.r + mx;
            for (int y = yy0; y < yy1 && isolated; y++)
            {
                int lo = rowStart[y], hi = rowStart[y + 1];
                // X1 > xl となる最初の連続を二分探索
                while (lo < hi)
                {
                    int mid = (lo + hi) >> 1;
                    if (runs[mid].X1 <= xl) lo = mid + 1; else hi = mid;
                }
                for (int i = lo; i < rowStart[y + 1] && runs[i].X0 < xr; i++)
                    if (root[i] != rt) { isolated = false; break; }
            }
            if (isolated) result.Add(rect);
        }
        result.Sort((a, c) => a.Y != c.Y ? a.Y.CompareTo(c.Y) : a.X.CompareTo(c.X));
        return result;
    }

    /// <summary>点を白にするときの範囲（にじみも消すため1画素広げる）。</summary>
    public static PixelRect EraseRect(PixelRect speck) => speck.Inflate(1, 1);
}
