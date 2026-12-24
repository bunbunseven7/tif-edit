using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TifEdit.Core;

namespace TifEdit;

/// <summary>画素バッファと WPF の画像の橋渡し。</summary>
public static class Imaging
{
    public static PixelFormat FormatOf(PageBuffer b) => b.Bpp == 3 ? PixelFormats.Rgb24 : PixelFormats.Gray8;

    public static WriteableBitmap ToWriteable(PageBuffer b)
    {
        var wb = new WriteableBitmap(b.Width, b.Height, 96, 96, FormatOf(b), null);
        wb.WritePixels(new Int32Rect(0, 0, b.Width, b.Height), b.Data, b.Stride, 0);
        return wb;
    }

    public static void Update(WriteableBitmap wb, PageBuffer b, PixelRect r)
    {
        r = r.Intersect(b.Bounds);
        if (r.IsEmpty) return;
        wb.WritePixels(new Int32Rect(r.X, r.Y, r.Width, r.Height), b.Data, b.Stride, r.X, r.Y);
    }

    /// <summary>
    /// 縮小表示の画像を描く（dst の大きさに合わせる）。細い線や小さな点が消えないよう、
    /// 平均と最も濃い値の中間を使う。対象は dst 上の [tx0,tx1)×[ty0,ty1)。
    /// </summary>
    public static void RenderReduced(PageBuffer b, WriteableBitmap dst, int tx0, int ty0, int tx1, int ty1)
    {
        int tw = dst.PixelWidth, th = dst.PixelHeight;
        tx0 = Math.Clamp(tx0, 0, tw); tx1 = Math.Clamp(tx1, 0, tw);
        ty0 = Math.Clamp(ty0, 0, th); ty1 = Math.Clamp(ty1, 0, th);
        if (tx1 <= tx0 || ty1 <= ty0) return;
        double fx = (double)b.Width / tw, fy = (double)b.Height / th;
        int bpp = b.Bpp;
        int rowBytes = (tx1 - tx0) * bpp;
        var outBuf = new byte[rowBytes * (ty1 - ty0)];
        var src = b.Data;
        Parallel.For(ty0, ty1, ty =>
        {
            int y0 = (int)(ty * fy), y1 = Math.Max(y0 + 1, Math.Min(b.Height, (int)((ty + 1) * fy)));
            int o = (ty - ty0) * rowBytes;
            Span<int> sum = stackalloc int[3];
            Span<int> min = stackalloc int[3];
            for (int tx = tx0; tx < tx1; tx++)
            {
                int x0 = (int)(tx * fx), x1 = Math.Max(x0 + 1, Math.Min(b.Width, (int)((tx + 1) * fx)));
                sum.Clear();
                min.Fill(255);
                for (int y = y0; y < y1; y++)
                {
                    int i = y * b.Stride + x0 * bpp, end = y * b.Stride + x1 * bpp;
                    if (bpp == 1)
                    {
                        for (; i < end; i++) { int v = src[i]; sum[0] += v; if (v < min[0]) min[0] = v; }
                    }
                    else
                    {
                        for (; i < end; i += 3)
                            for (int c = 0; c < 3; c++) { int v = src[i + c]; sum[c] += v; if (v < min[c]) min[c] = v; }
                    }
                }
                int n = (y1 - y0) * (x1 - x0);
                for (int c = 0; c < bpp; c++)
                    outBuf[o + c] = (byte)((sum[c] / n + min[c]) / 2);
                o += bpp;
            }
        });
        dst.WritePixels(new Int32Rect(tx0, ty0, tx1 - tx0, ty1 - ty0), outBuf, rowBytes, 0);
    }

    /// <summary>
    /// 縮小した画像を作る（ページ一覧・印刷プレビュー用）。dpi が縦横で違うときは正しい比率にする。
    /// </summary>
    public static BitmapSource Downscale(PageBuffer b, double xDpi, double yDpi, int maxW, int maxH)
    {
        double physW = b.Width / xDpi, physH = b.Height / yDpi;
        double s = Math.Min(maxW / physW, maxH / physH);
        int tw = Math.Max(1, (int)Math.Round(physW * s)), th = Math.Max(1, (int)Math.Round(physH * s));
        int bpp = b.Bpp;
        var dst = new byte[tw * th * bpp];
        double fx = (double)b.Width / tw, fy = (double)b.Height / th;
        int stepX = Math.Max(1, (int)(fx / 8)), stepY = Math.Max(1, (int)(fy / 8));
        var src = b.Data;
        Parallel.For(0, th, ty =>
        {
            int y0 = (int)(ty * fy), y1 = Math.Max(y0 + 1, Math.Min(b.Height, (int)((ty + 1) * fy)));
            for (int tx = 0; tx < tw; tx++)
            {
                int x0 = (int)(tx * fx), x1 = Math.Max(x0 + 1, Math.Min(b.Width, (int)((tx + 1) * fx)));
                int s0 = 0, s1 = 0, s2 = 0, n = 0, m0 = 255, m1 = 255, m2 = 255;
                for (int y = y0; y < y1; y += stepY)
                {
                    int row = y * b.Stride;
                    for (int x = x0; x < x1; x += stepX)
                    {
                        int i = row + x * bpp;
                        int v = src[i]; s0 += v; if (v < m0) m0 = v;
                        if (bpp == 3)
                        {
                            v = src[i + 1]; s1 += v; if (v < m1) m1 = v;
                            v = src[i + 2]; s2 += v; if (v < m2) m2 = v;
                        }
                        n++;
                    }
                }
                int o = (ty * tw + tx) * bpp;
                // 細い線が消えないよう、平均と最も濃い値の中間にする
                dst[o] = (byte)((s0 / n + m0) / 2);
                if (bpp == 3) { dst[o + 1] = (byte)((s1 / n + m1) / 2); dst[o + 2] = (byte)((s2 / n + m2) / 2); }
            }
        });
        var bmp = BitmapSource.Create(tw, th, 96, 96, FormatOf(b), null, dst, tw * bpp);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>印刷用の画像。白黒は1bitにしてデータ量を抑える。dpi は実寸になるよう設定する。</summary>
    public static BitmapSource ForPrint(PageBuffer b, double xDpi, double yDpi)
    {
        BitmapSource bmp;
        if (b.Kind == PixelKind.Bilevel)
        {
            int stride = (b.Width + 7) / 8;
            var bits = new byte[stride * b.Height];
            Parallel.For(0, b.Height, y =>
            {
                int row = y * b.Width, o = y * stride;
                for (int x = 0; x < b.Width; x++)
                    if (b.Data[row + x] >= 128) bits[o + (x >> 3)] |= (byte)(0x80 >> (x & 7));
            });
            bmp = BitmapSource.Create(b.Width, b.Height, xDpi, yDpi, PixelFormats.BlackWhite, null, bits, stride);
        }
        else
        {
            bmp = BitmapSource.Create(b.Width, b.Height, xDpi, yDpi, FormatOf(b), null, b.Data, b.Stride);
        }
        bmp.Freeze();
        return bmp;
    }
}
