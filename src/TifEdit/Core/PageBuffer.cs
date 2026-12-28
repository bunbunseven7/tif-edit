using System.IO;
namespace TifEdit.Core;

/// <summary>画素の種類。内部では白=255で持つ。</summary>
public enum PixelKind { Bilevel, Gray8, Rgb8 }

/// <summary>1ページ分の画素。1画素あたり1バイト（白黒・グレー）または3バイト（RGB）。</summary>
public sealed class PageBuffer
{
    public int Width { get; }
    public int Height { get; }
    public PixelKind Kind { get; }
    public int Bpp { get; }
    public int Stride => Width * Bpp;
    public byte[] Data { get; }

    public PageBuffer(int width, int height, PixelKind kind, byte[]? data = null)
    {
        Width = width;
        Height = height;
        Kind = kind;
        Bpp = kind == PixelKind.Rgb8 ? 3 : 1;
        long size = (long)width * height * Bpp;
        if (size > Array.MaxLength) throw new NotSupportedException("画像が大きすぎます。");
        Data = data ?? new byte[size];
    }

    public PixelRect Bounds => new(0, 0, Width, Height);

    /// <summary>四角形の内側を白にする。画素そのものを書き換える。</summary>
    public void FillWhite(PixelRect r)
    {
        r = r.Intersect(Bounds);
        if (r.IsEmpty) return;
        for (int y = r.Y; y < r.Bottom; y++)
            Array.Fill(Data, (byte)255, y * Stride + r.X * Bpp, r.Width * Bpp);
    }

    /// <summary>楕円（rx, ry は画素数）の内側を白にする。</summary>
    public PixelRect FillWhiteEllipse(double cx, double cy, double rx, double ry)
    {
        var box = PixelRect.FromLTRB((int)Math.Floor(cx - rx), (int)Math.Floor(cy - ry),
                                     (int)Math.Ceiling(cx + rx) + 1, (int)Math.Ceiling(cy + ry) + 1).Intersect(Bounds);
        if (box.IsEmpty) return box;
        for (int y = box.Y; y < box.Bottom; y++)
        {
            double dy = (y + 0.5 - cy) / ry;
            double t = 1 - dy * dy;
            if (t < 0) continue;
            double half = rx * Math.Sqrt(t);
            int x0 = Math.Max(box.X, (int)Math.Round(cx - half));
            int x1 = Math.Min(box.Right, (int)Math.Round(cx + half));
            if (x1 > x0) Array.Fill(Data, (byte)255, y * Stride + x0 * Bpp, (x1 - x0) * Bpp);
        }
        return box;
    }

    /// <summary>暗い画素か（汚れの判定用）。</summary>
    public bool IsDark(int x, int y)
    {
        int i = y * Stride + x * Bpp;
        if (Bpp == 1) return Data[i] < 128;
        return (Data[i] * 299 + Data[i + 1] * 587 + Data[i + 2] * 114) < 128_000;
    }

    public byte[] CopyRect(PixelRect r)
    {
        var dst = new byte[r.Width * r.Height * Bpp];
        int rowBytes = r.Width * Bpp;
        for (int y = 0; y < r.Height; y++)
            Buffer.BlockCopy(Data, (r.Y + y) * Stride + r.X * Bpp, dst, y * rowBytes, rowBytes);
        return dst;
    }

    public void PasteRect(PixelRect r, byte[] src)
    {
        int rowBytes = r.Width * Bpp;
        for (int y = 0; y < r.Height; y++)
            Buffer.BlockCopy(src, y * rowBytes, Data, (r.Y + y) * Stride + r.X * Bpp, rowBytes);
    }

    // ---------------------------------------------------------------- 書き込み（ペン・四角・文字）

    static int Luma(byte r, byte g, byte b) => (r * 299 + g * 587 + b * 114 + 500) / 1000;

    /// <summary>この色を描くと、ページをカラーにする必要があるか（白黒に黒、グレーに灰色はそのまま描ける）。</summary>
    public static bool NeedsColor(PixelKind kind, byte r, byte g, byte b) => kind switch
    {
        PixelKind.Bilevel => r != 0 || g != 0 || b != 0,
        PixelKind.Gray8 => r != g || g != b,
        _ => false,
    };

    /// <summary>
    /// 色を重ねる。cover は r の範囲の濃さ（0〜255、1画素1バイト）。
    /// multiply=true は半透明のペン（乗算：下の文字が見えたまま）、false は不透明（四角・文字）。
    /// </summary>
    public void Blend(PixelRect r, byte[] cover, byte cr, byte cg, byte cb, bool multiply)
    {
        var clip = r.Intersect(Bounds);
        if (clip.IsEmpty) return;
        int lum = Luma(cr, cg, cb);
        Span<int> col = stackalloc int[3];
        if (Bpp == 3) { col[0] = cr; col[1] = cg; col[2] = cb; } else col[0] = lum;
        int bpp = Bpp;
        for (int y = clip.Y; y < clip.Bottom; y++)
        {
            int ci = (y - r.Y) * r.Width + (clip.X - r.X);
            int di = y * Stride + clip.X * bpp;
            for (int x = clip.X; x < clip.Right; x++, ci++, di += bpp)
            {
                int a = cover[ci];
                if (a == 0) continue;
                if (Kind == PixelKind.Bilevel)
                {
                    if (a < 128) continue;
                    int v = multiply ? Data[di] * lum / 255 : lum;
                    Data[di] = v < 128 ? (byte)0 : (byte)255;
                    continue;
                }
                for (int c = 0; c < bpp; c++)
                {
                    int d = Data[di + c];
                    int target = multiply ? d * col[c] / 255 : col[c];
                    Data[di + c] = (byte)(d + ((target - d) * a + (target > d ? 127 : -127)) / 255);
                }
            }
        }
    }

    /// <summary>右回りに 90°×turns 回した新しいバッファ（turns は負なら左回り）。</summary>
    public PageBuffer Rotate(int turns)
    {
        turns = ((turns % 4) + 4) % 4;
        if (turns == 0) return this;
        int w = Width, h = Height, bpp = Bpp;
        var nb = turns == 2 ? new PageBuffer(w, h, Kind) : new PageBuffer(h, w, Kind);
        var s = Data; var d = nb.Data;
        int nw = nb.Width;
        // 新しい画像の1行ずつ作る（書き込みが連続するので速い）
        Parallel.For(0, nb.Height, ny =>
        {
            int o = ny * nw * bpp;
            for (int nx = 0; nx < nw; nx++, o += bpp)
            {
                // 新しい (nx, ny) に来る元の画素
                int sx, sy;
                switch (turns)
                {
                    case 1: sx = ny; sy = h - 1 - nx; break;          // 右に90°
                    case 2: sx = w - 1 - nx; sy = h - 1 - ny; break;  // 180°
                    default: sx = w - 1 - ny; sy = nx; break;         // 左に90°
                }
                int i = (sy * w + sx) * bpp;
                d[o] = s[i];
                if (bpp == 3) { d[o + 1] = s[i + 1]; d[o + 2] = s[i + 2]; }
            }
        });
        return nb;
    }

    /// <summary>カラー（RGB）に変えた新しいバッファ。見た目は変わらない。</summary>
    public PageBuffer ToRgb()
    {
        if (Kind == PixelKind.Rgb8) return this;
        var nb = new PageBuffer(Width, Height, PixelKind.Rgb8);
        var s = Data; var d = nb.Data;
        Parallel.For(0, Height, y =>
        {
            int i = y * Width, o = y * Width * 3;
            for (int x = 0; x < Width; x++, i++, o += 3) { byte v = s[i]; d[o] = v; d[o + 1] = v; d[o + 2] = v; }
        });
        return nb;
    }

    /// <summary>グレーにした新しいバッファ（古い形式のJPEGのグレーを読むとき用）。</summary>
    public PageBuffer ToGray()
    {
        if (Bpp == 1) return this;
        var nb = new PageBuffer(Width, Height, PixelKind.Gray8);
        var s = Data; var d = nb.Data;
        Parallel.For(0, Height, y =>
        {
            int i = y * Width * 3, o = y * Width;
            for (int x = 0; x < Width; x++, i += 3, o++) d[o] = (byte)Luma(s[i], s[i + 1], s[i + 2]);
        });
        return nb;
    }
}

public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public static PixelRect FromLTRB(int l, int t, int r, int b) => new(l, t, Math.Max(0, r - l), Math.Max(0, b - t));

    public PixelRect Intersect(PixelRect o)
    {
        int l = Math.Max(X, o.X), t = Math.Max(Y, o.Y), r = Math.Min(Right, o.Right), b = Math.Min(Bottom, o.Bottom);
        return r > l && b > t ? FromLTRB(l, t, r, b) : default;
    }

    public PixelRect Union(PixelRect o)
    {
        if (IsEmpty) return o;
        if (o.IsEmpty) return this;
        return FromLTRB(Math.Min(X, o.X), Math.Min(Y, o.Y), Math.Max(Right, o.Right), Math.Max(Bottom, o.Bottom));
    }

    public PixelRect Inflate(int dx, int dy) => FromLTRB(X - dx, Y - dy, Right + dx, Bottom + dy);
}
