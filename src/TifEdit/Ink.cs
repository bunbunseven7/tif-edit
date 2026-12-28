using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TifEdit.Core;

namespace TifEdit;

/// <summary>
/// ペン・四角・文字を、画像の画素に描き込む。
/// WPF で形を画像と同じ細かさで描き（なめらかな縁の濃さを得る）、その濃さで色を重ねる。
/// 座標はすべて画像の画素。縦横の dpi が違う画像（FAX など）でも、紙の上で正しい形になるようにする。
/// </summary>
public static class Ink
{
    const int TileSize = 2048;

    /// <summary>書類用の文字の書体（Windows 10 にもあるもの）。</summary>
    public static readonly FontFamily DocFont = new("BIZ UDPGothic, Yu Gothic, Meiryo, MS PGothic");

    /// <summary>
    /// draw で描いた形（白で描く）の範囲に色を重ねる。bounds は形が入る範囲（画素）。
    /// rec に変更前の画素を記録する。重ねた範囲を返す。
    /// </summary>
    public static PixelRect Paint(PageBuffer buf, int page, UndoManager.Recorder rec, Rect bounds, Action<DrawingContext> draw, Color c, bool multiply)
    {
        var area = PixelRect.FromLTRB((int)Math.Floor(bounds.Left) - 1, (int)Math.Floor(bounds.Top) - 1,
                                      (int)Math.Ceiling(bounds.Right) + 1, (int)Math.Ceiling(bounds.Bottom) + 1).Intersect(buf.Bounds);
        if (area.IsEmpty) return default;
        var done = default(PixelRect);
        for (int y = area.Y; y < area.Bottom; y += TileSize)
            for (int x = area.X; x < area.Right; x += TileSize)
            {
                var tile = PixelRect.FromLTRB(x, y, Math.Min(x + TileSize, area.Right), Math.Min(y + TileSize, area.Bottom));
                var cover = Render(tile, draw);
                if (cover == null) continue;
                rec.Touch(page, buf, tile);
                buf.Blend(tile, cover, c.R, c.G, c.B, multiply);
                done = done.Union(tile);
            }
        return done;
    }

    /// <summary>tile の範囲だけを描いて、画素ごとの濃さ（0〜255）を返す。何も描かれなければ null。</summary>
    static byte[]? Render(PixelRect tile, Action<DrawingContext> draw)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.PushTransform(new TranslateTransform(-tile.X, -tile.Y));
            draw(dc);
            dc.Pop();
        }
        var rtb = new RenderTargetBitmap(tile.Width, tile.Height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var px = new byte[tile.Width * tile.Height * 4];
        rtb.CopyPixels(px, tile.Width * 4, 0);
        var cover = new byte[tile.Width * tile.Height];
        bool any = false;
        for (int i = 0; i < cover.Length; i++)
        {
            byte a = px[i * 4 + 3];
            cover[i] = a;
            any |= a != 0;
        }
        return any ? cover : null;
    }

    /// <summary>横方向の倍率。紙の上で縦横同じ長さになる座標（縦の画素が単位）→ 画像の画素。</summary>
    public static double XScale(PageInfo p) => p.XDpi / p.YDpi;

    public static double MmToPx(PageInfo p, double mm) => mm / 25.4 * p.YDpi;

    // ---------------------------------------------------------------- ペン

    /// <summary>ペンの線（points は画像の画素）。</summary>
    public static (Rect bounds, Action<DrawingContext> draw) Stroke(PageInfo p, IReadOnlyList<Point> points, double widthMm)
    {
        double k = XScale(p), w = MmToPx(p, widthMm);
        var pts = points.Select(q => new Point(q.X / k, q.Y)).ToList();
        var pen = new Pen(Brushes.White, w) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        pen.Freeze();
        Geometry geo;
        bool dot = pts.All(q => (q - pts[0]).Length < 0.5);
        if (dot) geo = new EllipseGeometry(pts[0], w / 2, w / 2);
        else
        {
            var sg = new StreamGeometry();
            using (var ctx = sg.Open())
            {
                ctx.BeginFigure(pts[0], false, false);
                ctx.PolyLineTo(pts.Skip(1).ToList(), true, true);
            }
            geo = sg;
        }
        geo.Freeze();
        var b = dot ? geo.Bounds : geo.GetRenderBounds(pen);
        var bounds = new Rect(b.X * k, b.Y, b.Width * k, b.Height);
        return (bounds, dc =>
        {
            dc.PushTransform(new ScaleTransform(k, 1));
            if (dot) dc.DrawGeometry(Brushes.White, null, geo); else dc.DrawGeometry(null, pen, geo);
            dc.Pop();
        });
    }

    // ---------------------------------------------------------------- 四角

    /// <summary>四角の枠（a, b は対角の2点、画像の画素）。fill は中を塗るとき。</summary>
    public static (Rect bounds, Action<DrawingContext> draw) RectShape(PageInfo p, Point a, Point b, double widthMm, bool fillOnly)
    {
        double k = XScale(p), w = MmToPx(p, widthMm);
        var r = new Rect(new Point(a.X / k, a.Y), new Point(b.X / k, b.Y));
        var pen = new Pen(Brushes.White, w) { LineJoin = PenLineJoin.Miter };
        pen.Freeze();
        var rb = fillOnly ? r : Rect.Inflate(r, w / 2, w / 2);
        var bounds = new Rect(rb.X * k, rb.Y, rb.Width * k, rb.Height);
        return (bounds, dc =>
        {
            dc.PushTransform(new ScaleTransform(k, 1));
            if (fillOnly) dc.DrawRectangle(Brushes.White, null, r); else dc.DrawRectangle(null, pen, r);
            dc.Pop();
        });
    }

    // ---------------------------------------------------------------- 文字

    /// <summary>文字の大きさ（ポイント）→ 画像の縦の画素。</summary>
    public static double PtToPx(PageInfo p, double pt) => pt / 72 * p.YDpi;

    public static Typeface TypefaceOf(bool bold) => new(DocFont, FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);

    /// <summary>文字の大きさ（ポイント）での、ふつうの行の高さ（画像の縦の画素）。</summary>
    public static double NormalLineHeightPx(PageInfo p, double sizePt, bool bold) =>
        new FormattedText("あ", CultureInfo.GetCultureInfo("ja-JP"), FlowDirection.LeftToRight, TypefaceOf(bold),
                          PtToPx(p, sizePt), Brushes.White, 1.0).Height;

    /// <summary>
    /// 文字（左上が origin、画像の画素）。lineSpacing は行の高さの倍率（1 = ふつう）。
    /// 1 以外のときは、入力欄（TextBlock.LineHeight・BlockLineHeight）と同じ行の高さにする。
    /// </summary>
    public static (Rect bounds, Action<DrawingContext> draw) Text(PageInfo p, string text, Point origin, double sizePt, bool bold, double lineSpacing = 1)
    {
        double k = XScale(p);
        var ft = new FormattedText(text, CultureInfo.GetCultureInfo("ja-JP"), FlowDirection.LeftToRight, TypefaceOf(bold),
                                   PtToPx(p, sizePt), Brushes.White, 1.0);
        if (Math.Abs(lineSpacing - 1) > 0.001) ft.LineHeight = NormalLineHeightPx(p, sizePt, bold) * lineSpacing;
        var geo = ft.BuildGeometry(new Point(0, 0));
        geo.Freeze();
        var gb = geo.Bounds;
        if (gb.IsEmpty) return (Rect.Empty, _ => { });
        var bounds = new Rect(origin.X + gb.X * k, origin.Y + gb.Y, gb.Width * k, gb.Height);
        return (bounds, dc =>
        {
            dc.PushTransform(new TranslateTransform(origin.X, origin.Y));
            dc.PushTransform(new ScaleTransform(k, 1));
            dc.DrawGeometry(Brushes.White, null, geo);
            dc.Pop();
            dc.Pop();
        });
    }
}
