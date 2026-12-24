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
