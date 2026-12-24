using BitMiracle.LibTiff.Classic;
using TifEdit.Core;

// サンプルTIFを作り、読み込み→編集→保存→読み直しを確かめる
string outDir = args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "samples");
Directory.CreateDirectory(outDir);
int failures = 0;
void Check(bool ok, string what) { Console.WriteLine((ok ? "OK   " : "NG   ") + what); if (!ok) failures++; }

// 1) A4 400dpi 白黒 G4 4ページ（文字の代わりの四角＋汚れの点＋「。」の代わりの文字近くの点）
string g4 = Path.Combine(outDir, "作業報告書.tif");
MakeBilevel(g4, 3307, 4677, 400, 400, Compression.CCITTFAX4, Photometric.MINISWHITE, 4, withSpecks: true, meta: true, thumb: true);
// 2) FAX 204×98dpi G3
string fax = Path.Combine(outDir, "fax_204x98.tif");
MakeBilevel(fax, 1728, 1143, 204, 98, Compression.CCITTFAX3, Photometric.MINISWHITE, 2, withSpecks: true, meta: false, thumb: false);
// 3) グレー LZW
string gray = Path.Combine(outDir, "gray_lzw.tif");
MakeGray(gray, 1654, 2339, 200);
// 4) RGB JPEG A3横
string rgb = Path.Combine(outDir, "drawing_a3_jpeg.tif");
MakeRgb(rgb, 2339, 1654, 200, Compression.JPEG);
// 5) パレット（編集できない）
string pal = Path.Combine(outDir, "palette.tif");
MakePalette(pal);

foreach (var f in new[] { g4, fax, gray, rgb })
{
    Console.WriteLine($"--- {Path.GetFileName(f)}");
    using var s = new EditSession(TiffFile.Open(f));
    var p0 = s.File.Pages[0];
    Check(s.Editable, $"編集できる: {p0.ColorLabel} {p0.DpiLabel} {p0.CompressionLabel} {p0.PaperLabel} pages={s.File.Pages.Count}");
    var buf = s.LoadPage(0);
    var t0 = DateTime.Now;
    var specks = SpeckDetector.Detect(buf, p0.XDpi, p0.YDpi, SpeckSize.Medium, null);
    Console.WriteLine($"     点の検出: {specks.Count}個 ({(DateTime.Now - t0).TotalMilliseconds:0}ms)");
    if (f == g4) Check(specks.Count == 7, "G4の汚れは7個（文字のそばの点は除く）");

    // 消しゴム的な変更と、点の消去を記録つきで
    var rec = s.History.Begin("test");
    foreach (var sp in specks) { var r = SpeckDetector.EraseRect(sp); rec.Touch(0, buf, r); buf.FillWhite(r); }
    var rr = new PixelRect(100, 100, 300, 200);
    rec.Touch(0, buf, rr); buf.FillWhite(rr);
    s.History.Commit(rec);
    s.MarkCurrentChanged();
    // 2ページ目へ切り替えてから戻す（一時ファイル経由）
    if (s.File.Pages.Count > 1) { s.LoadPage(1); s.LoadPage(0); }
    Check(SpeckDetector.Detect(s.Current!, p0.XDpi, p0.YDpi, SpeckSize.Medium, null).Count == 0 || f != g4, "消したあとは点が無い");
    s.ApplyHistory(false);
    Check(SpeckDetector.Detect(s.Current!, p0.XDpi, p0.YDpi, SpeckSize.Medium, null).Count == specks.Count, "元に戻すと点が戻る");
    s.ApplyHistory(true);

    string saved = Path.Combine(outDir, "saved_" + Path.GetFileName(f));
    File.Copy(f, saved, true);
    s.Dispose();
    using (var s2 = new EditSession(TiffFile.Open(saved)))
    {
        var b = s2.LoadPage(0);
        var rec2 = s2.History.Begin("x"); rec2.Touch(0, b, rr); b.FillWhite(rr); s2.History.Commit(rec2); s2.MarkCurrentChanged();
        Saver.Save(s2, saved, new SaveOptions { RemoveMetadata = true, JpegAsLzw = true }, null, CancellationToken.None);
        var p = s2.File.Pages[0];
        Check(p.BitsPerSample == p0.BitsPerSample && p.Photometric == p0.Photometric || p0.Compression == Compression.JPEG, "bit数・色は同じ");
        Check(Math.Abs(p.XDpi - p0.XDpi) < 0.5 && Math.Abs(p.YDpi - p0.YDpi) < 0.5, $"dpi は同じ ({p.DpiLabel})");
        Check(p.Compression == p0.Compression || (p0.Compression == Compression.JPEG && p.Compression == Compression.LZW), $"圧縮 {p.CompressionLabel}");
        Check(s2.File.Pages.Count == new TiffFileCount(f).Count, "ページ数は同じ");
        Check(p.TextTags.Count == 0 && p.OtherInfo.Count == 0, "付加情報・縮小画像は消えている");
        var b2 = s2.LoadPage(0);
        bool white = true;
        for (int y = rr.Y; y < rr.Bottom && white; y++) for (int x = rr.X; x < rr.Right; x++) if (b2.IsDark(x, y)) { white = false; break; }
        Check(white, "保存後も消した部分は白");
    }
}

Console.WriteLine("--- palette.tif");
using (var tf = TiffFile.Open(pal))
{
    Check(!tf.Editable, "パレットは編集できない: " + tf.UnsupportedReason);
    var b = tf.Decode(0);
    Check(b.Kind == PixelKind.Rgb8, "表示用にカラーで読める");
}

// JPEGのまま保存（画質は落ちるが形式は保つ）
Console.WriteLine("--- JPEGのまま保存");
{
    string jp = Path.Combine(outDir, "saved_keep_jpeg.tif");
    File.Copy(rgb, jp, true);
    using var s = new EditSession(TiffFile.Open(jp));
    var b = s.LoadPage(0); b.FillWhite(new PixelRect(0, 0, 50, 50)); s.MarkCurrentChanged();
    Saver.Save(s, jp, new SaveOptions { JpegAsLzw = false }, null, default);
    Check(s.File.Pages[0].Compression == Compression.JPEG && s.File.Pages[0].Kind == PixelKind.Rgb8, "JPEG・カラーのまま");
    var b2 = s.File.Decode(0);
    Check(!b2.IsDark(10, 10), "消した部分は白");
}

// 別名で保存（元のファイルは変えない）
Console.WriteLine("--- 別名で保存");
{
    string src = Path.Combine(outDir, "saveas_src.tif"), dst = Path.Combine(outDir, "saveas_dst.tif");
    File.Copy(g4, src, true);
    if (File.Exists(dst)) File.Delete(dst);
    var before = File.ReadAllBytes(src);
    using var s = new EditSession(TiffFile.Open(src));
    var b = s.LoadPage(2); b.FillWhite(new PixelRect(0, 0, 500, 500)); s.MarkCurrentChanged();
    Saver.Save(s, dst, new SaveOptions { RemoveMetadata = false }, null, default);
    Check(File.ReadAllBytes(src).SequenceEqual(before), "元のファイルはそのまま");
    Check(s.File.Path == dst && s.File.Pages.Count == 4, "保存先を開き直している");
    Check(s.File.Pages[0].TextTags.ContainsKey(TiffTag.ARTIST), "付加情報を残す選択では残る");
}

// 使用中のファイルへの上書き
Console.WriteLine("--- 使用中");
{
    string busy = Path.Combine(outDir, "busy.tif");
    File.Copy(gray, busy, true);
    using var s = new EditSession(TiffFile.Open(busy));
    var b = s.LoadPage(0); b.FillWhite(new PixelRect(0, 0, 10, 10)); s.MarkCurrentChanged();
    using (var other = new FileStream(busy, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        try { Saver.Save(s, busy, new SaveOptions(), null, default); Check(false, "使用中なのに保存された"); }
        catch (SaveException ex) { Check(true, "使用中は保存しない: " + ex.Message); }
    }
    Check(Directory.GetFiles(outDir, "*.tifedit-tmp", SearchOption.TopDirectoryOnly).Length == 0, "一時ファイルが残っていない");
    s.Dispose();
    using var s3 = new EditSession(TiffFile.Open(busy));
    Check(s3.File.Pages.Count == 1, "元のファイルは壊れていない");
}

Console.WriteLine(failures == 0 ? "すべてOK" : $"{failures}件 NG");
return failures == 0 ? 0 : 1;

// ---------------------------------------------------------------- サンプル作成

static void FillRect(byte[] px, int w, int x, int y, int rw, int rh, byte v)
{
    for (int yy = y; yy < y + rh; yy++) Array.Fill(px, v, yy * w + x, rw);
}

static void Dot(byte[] px, int w, int cx, int cy, int r)
{
    for (int y = -r; y <= r; y++) for (int x = -r; x <= r; x++) if (x * x + y * y <= r * r) px[(cy + y) * w + cx + x] = 0;
}

static byte[] PageImage(int w, int h, double dpiX, double dpiY, bool specks, int page)
{
    var px = new byte[w * h];
    Array.Fill(px, (byte)255);
    int X(double mm) => (int)(mm / 25.4 * dpiX);
    int Y(double mm) => (int)(mm / 25.4 * dpiY);
    // 表の枠
    FillRect(px, w, X(30), Y(30), X(150), 3, 0);
    FillRect(px, w, X(30), Y(60), X(150), 3, 0);
    FillRect(px, w, X(30), Y(30), 3, Y(30), 0);
    FillRect(px, w, X(180), Y(30), 3, Y(30) + 3, 0);
    // 文字の代わりの四角の並び＋文字のそばの小さい点（句点の代わり）
    for (int line = 0; line < 6 + page; line++)
    {
        int ty = Y(75 + line * 8);
        for (int c = 0; c < 20; c++) FillRect(px, w, X(30 + c * 5), ty, X(3.5), Y(3.5), 0);
        Dot(px, w, X(30 + 20 * 5) - X(0.8), ty + Y(3.2), Math.Max(1, X(0.25)));
    }
    if (specks)
    {
        // 汚れ：中くらいまで（直径0.3〜0.5mm）を7個
        var pts = new (double, double)[] { (20, 15), (170, 20), (40, 160), (110, 200), (30, 240), (160, 230), (90, 255) };
        foreach (var (mx, my) in pts)
            if (X(mx) < w - 10 && Y(my) < h - 10) Dot(px, w, X(mx), Y(my), Math.Max(1, (int)(0.2 / 25.4 * dpiX)));
        // 大きい汚れ（直径約1mm）は中くらいでは消えない
        if (Y(130) < h - 20) Dot(px, w, X(150), Y(130), (int)(0.5 / 25.4 * dpiX));
    }
    return px;
}

static void MakeBilevel(string path, int w, int h, float xdpi, float ydpi, Compression comp, Photometric pm, int pages, bool withSpecks, bool meta, bool thumb)
{
    using var t = Tiff.Open(path, "w");
    for (int p = 0; p < pages; p++)
    {
        var px = PageImage(w, h, xdpi, ydpi, withSpecks && p == 0, p);
        t.SetField(TiffTag.IMAGEWIDTH, w); t.SetField(TiffTag.IMAGELENGTH, h);
        t.SetField(TiffTag.BITSPERSAMPLE, 1); t.SetField(TiffTag.SAMPLESPERPIXEL, 1);
        t.SetField(TiffTag.PHOTOMETRIC, pm); t.SetField(TiffTag.COMPRESSION, comp);
        if (comp == Compression.CCITTFAX3) t.SetField(TiffTag.GROUP3OPTIONS, Group3Opt.ENCODING2D | Group3Opt.FILLBITS);
        t.SetField(TiffTag.XRESOLUTION, xdpi); t.SetField(TiffTag.YRESOLUTION, ydpi); t.SetField(TiffTag.RESOLUTIONUNIT, ResUnit.INCH);
        t.SetField(TiffTag.ROWSPERSTRIP, h);
        t.SetField(TiffTag.SUBFILETYPE, FileType.PAGE); t.SetField(TiffTag.PAGENUMBER, p, pages);
        if (meta) { t.SetField(TiffTag.ARTIST, "Sample Author"); t.SetField(TiffTag.DOCUMENTNAME, "secret-doc"); t.SetField(TiffTag.IMAGEDESCRIPTION, "comment"); }
        var line = new byte[(w + 7) / 8];
        for (int y = 0; y < h; y++)
        {
            Array.Clear(line);
            for (int x = 0; x < w; x++) if (px[y * w + x] < 128 == (pm == Photometric.MINISWHITE)) line[x >> 3] |= (byte)(0x80 >> (x & 7));
            t.WriteScanline(line, y);
        }
        t.WriteDirectory();
        if (thumb && p == 0)
        {
            // 縮小画像（サムネイル）
            t.SetField(TiffTag.SUBFILETYPE, FileType.REDUCEDIMAGE);
            t.SetField(TiffTag.IMAGEWIDTH, 64); t.SetField(TiffTag.IMAGELENGTH, 90);
            t.SetField(TiffTag.BITSPERSAMPLE, 8); t.SetField(TiffTag.SAMPLESPERPIXEL, 1);
            t.SetField(TiffTag.PHOTOMETRIC, Photometric.MINISBLACK); t.SetField(TiffTag.COMPRESSION, Compression.NONE);
            t.SetField(TiffTag.ROWSPERSTRIP, 90);
            var tl = new byte[64];
            for (int y = 0; y < 90; y++) { Array.Fill(tl, (byte)(y * 2)); t.WriteScanline(tl, y); }
            t.WriteDirectory();
        }
    }
}

static void MakeGray(string path, int w, int h, float dpi)
{
    var px = PageImage(w, h, dpi, dpi, true, 0);
    using var t = Tiff.Open(path, "w");
    t.SetField(TiffTag.IMAGEWIDTH, w); t.SetField(TiffTag.IMAGELENGTH, h);
    t.SetField(TiffTag.BITSPERSAMPLE, 8); t.SetField(TiffTag.SAMPLESPERPIXEL, 1);
    t.SetField(TiffTag.PHOTOMETRIC, Photometric.MINISBLACK); t.SetField(TiffTag.COMPRESSION, Compression.LZW);
    t.SetField(TiffTag.PREDICTOR, Predictor.HORIZONTAL);
    t.SetField(TiffTag.XRESOLUTION, dpi); t.SetField(TiffTag.YRESOLUTION, dpi); t.SetField(TiffTag.RESOLUTIONUNIT, ResUnit.INCH);
    t.SetField(TiffTag.ROWSPERSTRIP, 64);
    var line = new byte[w];
    for (int y = 0; y < h; y++) { for (int x = 0; x < w; x++) line[x] = px[y * w + x] < 128 ? (byte)30 : (byte)(235 + (x + y) % 20); t.WriteScanline(line, y); }
    t.WriteDirectory();
}

static void MakeRgb(string path, int w, int h, float dpi, Compression comp)
{
    var px = PageImage(w, h, dpi, dpi, true, 0);
    using var t = Tiff.Open(path, "w");
    t.SetField(TiffTag.IMAGEWIDTH, w); t.SetField(TiffTag.IMAGELENGTH, h);
    t.SetField(TiffTag.BITSPERSAMPLE, 8); t.SetField(TiffTag.SAMPLESPERPIXEL, 3);
    t.SetField(TiffTag.PHOTOMETRIC, Photometric.YCBCR); t.SetField(TiffTag.COMPRESSION, comp); t.SetField(TiffTag.PLANARCONFIG, PlanarConfig.CONTIG);
    t.SetField(TiffTag.JPEGCOLORMODE, JpegColorMode.RGB); t.SetField(TiffTag.JPEGQUALITY, 85);
    t.SetField(TiffTag.XRESOLUTION, dpi); t.SetField(TiffTag.YRESOLUTION, dpi); t.SetField(TiffTag.RESOLUTIONUNIT, ResUnit.INCH);
    t.SetField(TiffTag.ROWSPERSTRIP, 16);
    var line = new byte[w * 3];
    for (int y = 0; y < h; y++)
    {
        for (int x = 0; x < w; x++)
        {
            bool dark = px[y * w + x] < 128;
            line[x * 3] = dark ? (byte)20 : (byte)250; line[x * 3 + 1] = dark ? (byte)40 : (byte)248; line[x * 3 + 2] = dark ? (byte)120 : (byte)240;
        }
        t.WriteScanline(line, y);
    }
    t.WriteDirectory();
}

static void MakePalette(string path)
{
    using var t = Tiff.Open(path, "w");
    int w = 200, h = 100;
    t.SetField(TiffTag.IMAGEWIDTH, w); t.SetField(TiffTag.IMAGELENGTH, h);
    t.SetField(TiffTag.BITSPERSAMPLE, 8); t.SetField(TiffTag.SAMPLESPERPIXEL, 1);
    t.SetField(TiffTag.PHOTOMETRIC, Photometric.PALETTE); t.SetField(TiffTag.COMPRESSION, Compression.LZW);
    var r = new short[256]; var g = new short[256]; var b = new short[256];
    for (int i = 0; i < 256; i++) { r[i] = (short)(i * 257); g[i] = (short)((255 - i) * 257); b[i] = unchecked((short)(128 * 257)); }
    t.SetField(TiffTag.COLORMAP, r, g, b);
    t.SetField(TiffTag.ROWSPERSTRIP, h);
    var line = new byte[w];
    for (int y = 0; y < h; y++) { for (int x = 0; x < w; x++) line[x] = (byte)x; t.WriteScanline(line, y); }
    t.WriteDirectory();
}

sealed class TiffFileCount
{
    public int Count { get; }
    public TiffFileCount(string path) { using var f = TiffFile.Open(path); Count = f.Pages.Count; }
}
