using System.Windows;
using System.Windows.Media;
using TifEdit.Core;

namespace TifEdit;

/// <summary>画像の上に重ねて描くもの：囲んだ範囲、消しゴムの形、消える点の印。画像そのものは変えない。</summary>
public sealed class PageOverlay : FrameworkElement
{
    public int ImageWidth { get; set; } = 1;
    public int ImageHeight { get; set; } = 1;
    public PixelRect? Selection { get; set; }
    public bool SelectionOutside { get; set; }
    public Point? CursorAt { get; set; }
    public double CursorRx { get; set; }
    public double CursorRy { get; set; }
    public bool CursorSquare { get; set; }
    public IReadOnlyList<PixelRect> Markers { get; set; } = Array.Empty<PixelRect>();
    public ISet<int> Excluded { get; set; } = new HashSet<int>();

    // 描いている途中の線・四角（確定するまで画像は変えない）
    public IReadOnlyList<Point>? Stroke { get; set; }
    public (Point a, Point b)? Shape { get; set; }
    public bool ShapeFill { get; set; }
    /// <summary>線の太さ（縦の画素）。</summary>
    public double InkWidthPx { get; set; }
    public Color InkColor { get; set; } = Colors.Black;

    const double MarkerRadius = 10;

    static readonly Pen SelPen = MakePen("#2563EB", 1.5, true);
    static readonly Brush SelFill = Frozen(new SolidColorBrush(Color.FromArgb(0x40, 0x9D, 0xBC, 0xF7)));
    static readonly Brush OutsideFill = Frozen(new SolidColorBrush(Color.FromArgb(0x55, 0x9D, 0xBC, 0xF7)));
    static readonly Pen CursorPen = MakePen("#2563EB", 1.2, false);
    static readonly Pen CursorPen2 = MakePen("#FFFFFF", 3, false);
    static readonly Pen MarkerPen = MakePen("#E8730C", 2, false);
    static readonly Brush MarkerFill = Frozen(new SolidColorBrush(Color.FromArgb(0xC8, 0xFD, 0xE3, 0xCF)));
    static readonly Pen ExcludedPen = MakePen("#8A94A6", 1.5, true);
    static readonly Brush DotBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x1F, 0x23, 0x28)));

    static T Frozen<T>(T f) where T : Freezable { f.Freeze(); return f; }
    static Pen MakePen(string color, double w, bool dash)
    {
        var p = new Pen(new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)), w);
        if (dash) p.DashStyle = new DashStyle(new double[] { 3, 2 }, 0);
        p.Freeze();
        return p;
    }

    public PageOverlay() => IsHitTestVisible = false;

    public double Sx => ActualWidth / ImageWidth;
    public double Sy => ActualHeight / ImageHeight;

    public Rect ToScreen(PixelRect r) => new(r.X * Sx, r.Y * Sy, r.Width * Sx, r.Height * Sy);
    public Point ToPixel(Point screen) => new(screen.X / Sx, screen.Y / Sy);

    /// <summary>画面上の位置にある印の番号。なければ -1。</summary>
    public int HitMarker(Point screen)
    {
        int best = -1;
        double bestD = (MarkerRadius + 4) * (MarkerRadius + 4);
        for (int i = 0; i < Markers.Count; i++)
        {
            var c = Center(Markers[i]);
            double d = (c.X - screen.X) * (c.X - screen.X) + (c.Y - screen.Y) * (c.Y - screen.Y);
            if (d <= bestD) { bestD = d; best = i; }
        }
        return best;
    }

    Point Center(PixelRect r) => new((r.X + r.Width / 2.0) * Sx, (r.Y + r.Height / 2.0) * Sy);

    protected override void OnRender(DrawingContext dc)
    {
        if (Selection is { IsEmpty: false } sel)
        {
            var r = ToScreen(sel);
            if (SelectionOutside)
            {
                var all = new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight));
                var hole = new CombinedGeometry(GeometryCombineMode.Exclude, all, new RectangleGeometry(r));
                dc.DrawGeometry(OutsideFill, null, hole);
            }
            else dc.DrawRectangle(SelFill, null, r);
            dc.DrawRectangle(null, SelPen, r);
        }

        for (int i = 0; i < Markers.Count; i++)
        {
            var c = Center(Markers[i]);
            bool ex = Excluded.Contains(i);
            if (ex)
            {
                dc.DrawEllipse(null, ExcludedPen, c, MarkerRadius, MarkerRadius);
            }
            else
            {
                dc.DrawEllipse(MarkerFill, MarkerPen, c, MarkerRadius, MarkerRadius);
                // 縮小表示でも点の位置が分かるよう、中心に小さな点
                var m = Markers[i];
                double rw = Math.Max(1.6, m.Width * Sx / 2), rh = Math.Max(1.6, m.Height * Sy / 2);
                dc.DrawEllipse(DotBrush, null, c, Math.Min(rw, 5), Math.Min(rh, 5));
            }
        }

        if (Stroke is { Count: > 0 } st)
        {
            // 半透明のペン：仕上がりに近い見え方（重なっても濃くならないよう1つの形で描く）
            var brush = new SolidColorBrush(Color.FromArgb(0x99, InkColor.R, InkColor.G, InkColor.B));
            var pen = new Pen(brush, Math.Max(1, InkWidthPx * Sy)) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            var pts = st.Select(q => new Point(q.X * Sx, q.Y * Sy)).ToList();
            if (pts.All(q => (q - pts[0]).Length < 0.5)) dc.DrawEllipse(brush, null, pts[0], pen.Thickness / 2, pen.Thickness / 2);
            else
            {
                var sg = new StreamGeometry();
                using (var ctx = sg.Open()) { ctx.BeginFigure(pts[0], false, false); ctx.PolyLineTo(pts.Skip(1).ToList(), true, true); }
                dc.DrawGeometry(null, pen, sg);
            }
        }

        if (Shape is { } sh)
        {
            var r = new Rect(new Point(sh.a.X * Sx, sh.a.Y * Sy), new Point(sh.b.X * Sx, sh.b.Y * Sy));
            if (ShapeFill) dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(0x70, InkColor.R, InkColor.G, InkColor.B)), null, r);
            dc.DrawRectangle(null, new Pen(new SolidColorBrush(InkColor), Math.Max(1, InkWidthPx * Sy)) { LineJoin = PenLineJoin.Miter }, r);
        }

        if (CursorAt is { } p)
        {
            var c = new Point(p.X * Sx, p.Y * Sy);
            double rx = Math.Max(2, CursorRx * Sx), ry = Math.Max(2, CursorRy * Sy);
            if (CursorSquare)
            {
                var r = new Rect(c.X - rx, c.Y - ry, rx * 2, ry * 2);
                dc.DrawRectangle(null, CursorPen2, r);
                dc.DrawRectangle(null, CursorPen, r);
            }
            else
            {
                dc.DrawEllipse(null, CursorPen2, c, rx, ry);
                dc.DrawEllipse(null, CursorPen, c, rx, ry);
            }
        }
    }
}
