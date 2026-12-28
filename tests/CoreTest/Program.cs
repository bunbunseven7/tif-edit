using System.IO;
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

// 8bit×4（RGB＋透明度）LZW：編集でき、保存しても 8bit×4・LZW のまま
Console.WriteLine("--- 8bit×4（RGB＋α）");
{
    string rgba = Path.Combine(outDir, "rgba_lzw.tif");
    MakeRgba(rgba, 1654, 2339, 200);
    using var s = new EditSession(TiffFile.Open(rgba));
    var p0 = s.File.Pages[0];
    Check(s.Editable && p0.Kind == PixelKind.Rgb8 && p0.ExtraSamples == 1, $"編集できる: {p0.ColorLabel} 追加の値={p0.ExtraSamples}");
    var b = s.LoadPage(0);
    Check(b.IsDark(Px(30, 200) + 2, Px(30, 200) + 1), "表の線が読める");
    Check(!b.IsDark(5, 5) && b.Data[0] == 255, "透明な部分は白として読む");
    var rec = s.History.Begin("x"); var rr = new PixelRect(0, 0, 150, 150); rec.Touch(0, b, rr); b.FillWhite(rr); s.History.Commit(rec); s.MarkCurrentChanged();
    Saver.Save(s, rgba, new SaveOptions(), null, default);
    var p = s.File.Pages[0];
    Check(p.SamplesPerPixel == 4 && p.BitsPerSample == 8 && p.Compression == Compression.LZW && p.Kind == PixelKind.Rgb8, $"保存後も 8bit×{p.SamplesPerPixel}・{p.CompressionLabel}");
    var b2 = s.File.Decode(0);
    Check(b2.IsDark(Px(30, 200) + 2, Px(30, 200) + 1) && !b2.IsDark(100, 100), "保存後の画素が正しい");
}

// 古い形式のJPEG（6）：編集でき、保存は新しい形式のJPEG（またはLZW）
foreach (bool color in new[] { true, false })
{
    Console.WriteLine($"--- 古い形式のJPEG（{(color ? "カラー" : "グレー")}）");
    string oj = Path.Combine(outDir, color ? "ojpeg_color.tif" : "ojpeg_gray.tif");
    MakeOldJpeg(oj, 1248, 1760, 150, color, outDir);
    foreach (bool asLzw in new[] { true, false })
    {
        string work = Path.Combine(outDir, $"saved_ojpeg_{color}_{asLzw}.tif");
        File.Copy(oj, work, true);
        using var s = new EditSession(TiffFile.Open(work));
        var p0 = s.File.Pages[0];
        Check(p0.Compression == Compression.OJPEG && s.Editable, $"編集できる: {p0.ColorLabel} {p0.CompressionLabel} 理由={s.File.UnsupportedReason}");
        var b = s.LoadPage(0);
        Check(b.Kind == (color ? PixelKind.Rgb8 : PixelKind.Gray8), $"種類 {b.Kind}");
        int lx = Px(30, 150) + 1, ly = Px(30, 150) + 1;
        Check(b.IsDark(lx, ly) && !b.IsDark(Px(100, 150), Px(20, 150)), "線と白地が読める");
        b.FillWhite(new PixelRect(0, 0, 100, 100)); s.MarkCurrentChanged();
        Saver.Save(s, work, new SaveOptions { JpegAsLzw = asLzw }, null, default);
        var p = s.File.Pages[0];
        Check(p.Compression == (asLzw ? Compression.LZW : Compression.JPEG) && p.Kind == b.Kind, $"保存後 {p.CompressionLabel}（{(int)p.Compression}）{p.ColorLabel}");
        var b2 = s.File.Decode(0);
        Check(b2.IsDark(lx, ly) && !b2.IsDark(50, 50), "保存後の画素が正しい");
    }
}

// 書き込み：白黒に色を描くとカラーになり、元に戻すと白黒に戻る。他のページは白黒のまま
Console.WriteLine("--- 書き込み（白黒→カラー）");
{
    string src = Path.Combine(outDir, "draw_g4.tif");
    File.Copy(g4, src, true);
    using var s = new EditSession(TiffFile.Open(src));
    var b = s.LoadPage(0);
    int tx = Px(30, 400) + 2, ty = Px(75, 400) + 2;           // 文字の代わりの四角の中（黒）
    Check(b.IsDark(tx, ty), "下に黒い文字がある");
    var rec = s.History.Begin("ペン");
    s.ConvertCurrentToRgb(rec);
    var cur = s.Current!;
    Check(cur.Kind == PixelKind.Rgb8 && s.KindOf(0) == PixelKind.Rgb8 && s.KindChanged(0), "カラーになった");
    var area = new PixelRect(tx - 100, ty - 10, 600, 80);
    var cover = new byte[area.Width * area.Height]; Array.Fill(cover, (byte)255);
    rec.Touch(0, cur, area);
    cur.Blend(area, cover, 255, 214, 0, multiply: true);       // 黄色の半透明ペン
    s.History.Commit(rec);
    s.MarkCurrentChanged();
    int wi = (ty * cur.Width + tx - 50) * 3;                   // 白かった所
    Check(cur.Data[wi] == 255 && cur.Data[wi + 1] == 214 && cur.Data[wi + 2] == 0, "白地は黄色になる");
    Check(cur.IsDark(tx, ty), "下の文字は黒いまま見える");
    // 不透明な四角（赤）
    var rec2 = s.History.Begin("四角");
    var r2 = new PixelRect(10, 10, 50, 50); var c2 = new byte[2500]; Array.Fill(c2, (byte)255);
    rec2.Touch(0, cur, r2); cur.Blend(r2, c2, 220, 38, 38, multiply: false); s.History.Commit(rec2);
    Check(cur.Data[(20 * cur.Width + 20) * 3] == 220, "四角は不透明");
    // 別ページへ移って戻る（一時ファイルでもカラーのまま）
    s.LoadPage(1); s.LoadPage(0);
    Check(s.Current!.Kind == PixelKind.Rgb8 && s.Current.Data[wi + 1] == 214, "ページを移ってもカラーのまま");
    // 元に戻す ×2 → 白黒に戻る、やり直し ×2 → カラー
    s.ApplyHistory(false); s.ApplyHistory(false);
    Check(s.Current!.Kind == PixelKind.Bilevel && !s.KindChanged(0) && s.Current.IsDark(tx, ty) && !s.Current.IsDark(tx - 50, ty), "元に戻すと白黒に戻る");
    s.ApplyHistory(true); s.ApplyHistory(true);
    Check(s.Current!.Kind == PixelKind.Rgb8 && s.Current.Data[wi + 1] == 214 && s.Current.Data[(20 * cur.Width + 20) * 3] == 220, "やり直すとカラーに戻る");
    // 白黒に黒で描くのは白黒のまま
    Check(!PageBuffer.NeedsColor(PixelKind.Bilevel, 0, 0, 0) && PageBuffer.NeedsColor(PixelKind.Bilevel, 255, 214, 0), "黒は白黒のまま描ける");
    Saver.Save(s, src, new SaveOptions(), null, default);
    var p0 = s.File.Pages[0]; var p1 = s.File.Pages[1];
    Check(p0.Kind == PixelKind.Rgb8 && p0.Compression == Compression.LZW, $"描いたページはカラー（{p0.ColorLabel}・{p0.CompressionLabel}）");
    Check(p1.Kind == PixelKind.Bilevel && p1.Compression == Compression.CCITTFAX4, $"他のページは白黒のまま（{p1.ColorLabel}・{p1.CompressionLabel}）");
    var b3 = s.File.Decode(0);
    Check(b3.IsDark(tx, ty) && b3.Data[wi + 1] == 214, "保存後も黄色の下に文字が見える");
}

// グレーの元に戻す（白黒→カラーを含まない従来の動き）も確かめる
Console.WriteLine("--- グレーに灰色・黒で描く");
{
    using var s = new EditSession(TiffFile.Open(gray));
    var b = s.LoadPage(0);
    Check(!PageBuffer.NeedsColor(PixelKind.Gray8, 80, 80, 80) && PageBuffer.NeedsColor(PixelKind.Gray8, 255, 0, 0), "灰色はグレーのまま、赤はカラー");
    var r = new PixelRect(0, 0, 10, 10); var c = new byte[100]; Array.Fill(c, (byte)128);
    b.Blend(r, c, 0, 0, 0, multiply: false);
    Check(b.Data[0] > 100 && b.Data[0] < 160, $"半分の濃さで重なる（{b.Data[0]}）");
}

// 書いた文字を直す：その文字で変えた範囲だけを、書く前の画素に戻す
Console.WriteLine("--- 書いた文字を取り除く（直す・動かす）");
{
    using var s = new EditSession(TiffFile.Open(g4));
    var b = s.LoadPage(0);
    int tx = Px(30, 400) + 2, ty = Px(75, 400) + 2;            // 元からある黒い文字
    b.FillWhite(PixelRect.FromLTRB(tx + 30, ty - 5, tx + 160, ty + 130));   // 書き込む所を白地にしておく（記録しない）
    bool orig = b.IsDark(tx, ty);
    // 黒い「文字」を、元の文字のすぐ右（同じタイル）に書く
    var t1 = new PixelRect(tx + 40, ty, 30, 20); var c1 = new byte[600]; Array.Fill(c1, (byte)255);
    var rec = s.History.Begin("文字入れ"); rec.Touch(0, b, t1); b.Blend(t1, c1, 0, 0, 0, false); s.History.Commit(rec);
    var textEntry = rec.Entry;
    Check(b.IsDark(tx + 50, ty + 5) && !s.History.ChangedAfter(textEntry, 0), "書いた直後は取り除ける");
    // 取り除いて、取りやめる
    var lift = s.History.Begin("文字の編集");
    s.History.RestoreBefore(textEntry, 0, b, lift);
    Check(!b.IsDark(tx + 50, ty + 5) && b.IsDark(tx, ty) == orig, "取り除くと白に戻り、元の文字は残る");
    lift.Revert(0, b);
    Check(b.IsDark(tx + 50, ty + 5), "取りやめると文字が戻る");
    // 離れた所（同じタイル内）に黄色のペン：ページがカラーになっても取り除ける
    var rec2 = s.History.Begin("ペン"); s.ConvertCurrentToRgb(rec2); b = s.Current!;
    var pr = new PixelRect(tx + 120, ty, 20, 20); var pc = new byte[400]; Array.Fill(pc, (byte)255);
    rec2.Touch(0, b, pr); b.Blend(pr, pc, 255, 214, 0, true); s.History.Commit(rec2);
    Check(!s.History.ChangedAfter(textEntry, 0), "重ならない書き込みの後でも取り除ける");
    // 動かす：取り除いて別の所に書く（1回の操作）
    var mv = s.History.Begin("文字の移動");
    s.History.RestoreBefore(textEntry, 0, b, mv);
    var t2 = new PixelRect(tx + 40, ty + 100, 30, 20);
    mv.Touch(0, b, t2); b.Blend(t2, c1, 0, 0, 0, false); s.History.Commit(mv);
    int yi = (ty * b.Width + tx + 125) * 3;
    Check(!b.IsDark(tx + 50, ty + 5) && b.IsDark(tx + 50, ty + 105) && b.Data[yi + 1] == 214 && b.IsDark(tx, ty) == orig,
          "動かすと元の場所は白、新しい場所に文字、ペンと元の文字はそのまま");
    s.ApplyHistory(false);
    Check(s.Current!.IsDark(tx + 50, ty + 5) && !s.Current.IsDark(tx + 50, ty + 105), "元に戻すと元の場所に戻る");
    // 文字に重ねて消しゴム → もう取り除けない
    var er = s.History.Begin("消しゴム"); var ebox = new PixelRect(tx + 45, ty, 10, 10);
    er.Touch(0, s.Current, ebox); s.Current.FillWhite(ebox); s.History.Commit(er);
    Check(s.History.ChangedAfter(textEntry, 0), "上から消しゴムを使うと取り除けない");
    s.ApplyHistory(false);
    Check(!s.History.ChangedAfter(textEntry, 0), "消しゴムを元に戻すとまた取り除ける");
    s.ApplyHistory(false); s.ApplyHistory(false);
    Check(!s.History.IsApplied(textEntry) && s.History.ChangedAfter(textEntry, 0), "文字入れを元に戻すと取り除けない");
}

// 回転：画素そのものを回す。縦横・dpi が入れ替わり、元に戻すと逆に回る
Console.WriteLine("--- 回転");
{
    // 小さな画像で画素の行き先を確かめる（3×2、右上だけ黒）
    var small = new PageBuffer(3, 2, PixelKind.Gray8, new byte[] { 255, 255, 0, 255, 255, 255 });
    var r1 = small.Rotate(1); var r2 = small.Rotate(2); var r3 = small.Rotate(-1);
    Check(r1.Width == 2 && r1.Height == 3 && r1.Data[5] == 0, "右に90°：右上の点は右下へ");
    Check(r2.Width == 3 && r2.Data[3] == 0, "180°：右上の点は左下へ");
    Check(r3.Width == 2 && r3.Data[0] == 0, "左に90°：右上の点は左上へ");
    var rgb3 = new PageBuffer(2, 1, PixelKind.Rgb8, new byte[] { 10, 20, 30, 40, 50, 60 });
    var rr = rgb3.Rotate(1);
    Check(rr.Width == 1 && rr.Height == 2 && rr.Data[0] == 10 && rr.Data[3] == 40, "カラーも色の順のまま回る");

    // FAX（204×98dpi）を右に回して保存：縦横と dpi が入れ替わる
    string src = Path.Combine(outDir, "rotate_fax.tif");
    File.Copy(fax, src, true);
    using var s = new EditSession(TiffFile.Open(src));
    var b = s.LoadPage(0);
    var p0 = s.File.Pages[0];
    int w0 = b.Width, h0 = b.Height;
    // 目印：左上に黒い四角を描く（記録しない）
    for (int y = 5; y < 25; y++) for (int x = 5; x < 45; x++) b.Data[y * b.Width + x] = 0;
    var rec = s.History.Begin("右に回転");
    s.Rotate(new[] { 0 }, 1, rec); s.History.Commit(rec);
    var c = s.Current!;
    var info = s.CurrentInfo;
    Check(c.Width == h0 && c.Height == w0 && info.Width == h0 && info.Height == w0, $"縦横が入れ替わる（{w0}×{h0} → {c.Width}×{c.Height}）");
    Check(Math.Abs(info.XDpi - p0.YDpi) < 0.5 && Math.Abs(info.YDpi - p0.XDpi) < 0.5, $"dpi も入れ替わる（{info.DpiLabel}）");
    Check(c.IsDark(c.Width - 10, 10) && !c.IsDark(10, 10), "左上の目印は右上へ");
    Check(Math.Abs(info.WidthMm - p0.HeightMm) < 0.5, "紙の上の大きさも入れ替わる");
    // 2ページ目へ移って戻る（一時ファイルから回したまま読める）
    s.LoadPage(1); s.LoadPage(0);
    Check(s.Current!.Width == h0 && s.Current.IsDark(s.Current.Width - 10, 10), "ページを移っても回したまま");
    // 元に戻す → やり直し
    s.ApplyHistory(false);
    Check(s.Current!.Width == w0 && s.CurrentInfo.Width == w0 && s.Current.IsDark(10, 10) && s.TurnsOf(0) == 0, "元に戻すと元の向き");
    s.ApplyHistory(true);
    Check(s.Current!.Width == h0 && s.TurnsOf(0) == 1, "やり直すとまた回る");
    // すべてのページを 180°（表示していないページも）
    var rec2 = s.History.Begin("180°回転（すべてのページ）");
    s.Rotate(Enumerable.Range(0, s.File.Pages.Count).ToList(), 2, rec2); s.History.Commit(rec2);
    Check(s.TurnsOf(0) == 3 && s.TurnsOf(1) == 2 && s.Current!.IsDark(10, s.Current.Height - 11), "すべてのページを180°（1ページ目は左上の目印が左下へ）");
    Saver.Save(s, src, new SaveOptions(), null, default);
    var q0 = s.File.Pages[0]; var q1 = s.File.Pages[1];
    Check(q0.Width == h0 && q0.Height == w0 && Math.Abs(q0.XDpi - p0.YDpi) < 0.5 && q0.Compression == p0.Compression, $"保存後：1ページ目は縦横・dpi が入れ替わり、圧縮はそのまま（{q0.Width}×{q0.Height} {q0.DpiLabel} {q0.CompressionLabel}）");
    Check(q1.Width == w0 && Math.Abs(q1.XDpi - p0.XDpi) < 0.5, "保存後：180°のページは縦横そのまま");
    var d0 = s.File.Decode(0);
    Check(d0.IsDark(10, d0.Height - 11) && !d0.IsDark(10, 10), "保存後も目印は回した位置");
    Check(s.TurnsOf(0) == 0 && !s.History.CanUndo, "保存すると回転の記録は片付く");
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

static int Px(double mm, double dpi) => (int)(mm / 25.4 * dpi);

static void MakeRgba(string path, int w, int h, float dpi)
{
    var px = PageImage(w, h, dpi, dpi, false, 0);
    using var t = Tiff.Open(path, "w");
    t.SetField(TiffTag.IMAGEWIDTH, w); t.SetField(TiffTag.IMAGELENGTH, h);
    t.SetField(TiffTag.BITSPERSAMPLE, 8); t.SetField(TiffTag.SAMPLESPERPIXEL, 4);
    t.SetField(TiffTag.PHOTOMETRIC, Photometric.RGB); t.SetField(TiffTag.COMPRESSION, Compression.LZW);
    t.SetField(TiffTag.PREDICTOR, Predictor.HORIZONTAL);
    t.SetField(TiffTag.EXTRASAMPLES, 1, new short[] { 2 });
    t.SetField(TiffTag.PLANARCONFIG, PlanarConfig.CONTIG);
    t.SetField(TiffTag.XRESOLUTION, dpi); t.SetField(TiffTag.YRESOLUTION, dpi); t.SetField(TiffTag.RESOLUTIONUNIT, ResUnit.INCH);
    t.SetField(TiffTag.ROWSPERSTRIP, 32);
    var line = new byte[w * 4];
    for (int y = 0; y < h; y++)
    {
        for (int x = 0; x < w; x++)
        {
            bool dark = px[y * w + x] < 128;
            int o = x * 4;
            line[o] = dark ? (byte)10 : (byte)0; line[o + 1] = dark ? (byte)10 : (byte)0; line[o + 2] = dark ? (byte)10 : (byte)0;
            line[o + 3] = dark ? (byte)255 : (byte)0;   // 白地は透明（黒い色の値でも、白として扱われるべき）
        }
        t.WriteScanline(line, y);
    }
    t.WriteDirectory();
}

/// <summary>
/// 古い形式のJPEG（圧縮6）のTIFを作る。LibTiff では書けないため、Windows のJPEG作成機能で作った
/// JPEGを、JPEGInterchangeFormat 付きのTIFとして自分で組み立てる。
/// </summary>
static void MakeOldJpeg(string path, int w, int h, float dpi, bool color, string workDir)
{
    var px = PageImage(w, h, dpi, dpi, false, 0);
    int bpp = color ? 3 : 1;
    var data = new byte[w * h * bpp];
    for (int i = 0; i < w * h; i++)
    {
        byte v = px[i] < 128 ? (byte)20 : (byte)250;
        if (color) { data[i * 3] = v; data[i * 3 + 1] = v; data[i * 3 + 2] = (byte)Math.Min(255, v + 5); }
        else data[i] = v;
    }
    var src = System.Windows.Media.Imaging.BitmapSource.Create(w, h, dpi, dpi,
        color ? System.Windows.Media.PixelFormats.Rgb24 : System.Windows.Media.PixelFormats.Gray8, null, data, w * bpp);
    var enc = new System.Windows.Media.Imaging.JpegBitmapEncoder { QualityLevel = 90 };
    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(src));
    using var ms = new MemoryStream();
    enc.Save(ms);
    var jpg = ms.ToArray();
    if (jpg.Length < 4 || jpg[0] != 0xFF || jpg[1] != 0xD8) throw new InvalidDataException("JPEGを作れませんでした。");

    var entries = new List<(ushort tag, ushort type, uint count, byte[] value)>();
    byte[] U16(params ushort[] v) => v.SelectMany(BitConverter.GetBytes).ToArray();
    byte[] U32(params uint[] v) => v.SelectMany(BitConverter.GetBytes).ToArray();
    // 値の場所は後で決める（jpeg と有理数は末尾に置く）
    int nTags = 16;
    int ifdSize = 2 + nTags * 12 + 4;
    uint dataStart = (uint)(8 + ifdSize);
    uint bpsOff = dataStart, xresOff = bpsOff + 8, yresOff = xresOff + 8, jpgOff = yresOff + 8;
    entries.Add((256, 4, 1, U32((uint)w)));
    entries.Add((257, 4, 1, U32((uint)h)));
    entries.Add(color ? ((ushort)258, (ushort)3, 3u, U32(bpsOff)) : ((ushort)258, (ushort)3, 1u, U16(8, 0)));
    entries.Add((259, 3, 1, U16(6, 0)));
    entries.Add((262, 3, 1, U16(color ? (ushort)6 : (ushort)1, 0)));
    entries.Add((273, 4, 1, U32(jpgOff)));
    entries.Add((277, 3, 1, U16(color ? (ushort)3 : (ushort)1, 0)));
    entries.Add((278, 4, 1, U32((uint)h)));
    entries.Add((279, 4, 1, U32((uint)jpg.Length)));
    entries.Add((282, 5, 1, U32(xresOff)));
    entries.Add((283, 5, 1, U32(yresOff)));
    entries.Add((284, 3, 1, U16(1, 0)));
    entries.Add((296, 3, 1, U16(2, 0)));
    entries.Add((513, 4, 1, U32(jpgOff)));
    entries.Add((514, 4, 1, U32((uint)jpg.Length)));
    entries.Add(color ? ((ushort)530, (ushort)3, 2u, U16(2, 2)) : ((ushort)531, (ushort)3, 1u, U16(1, 0)));
    using var fs = new FileStream(path, FileMode.Create);
    using var bw = new BinaryWriter(fs);
    bw.Write((byte)'I'); bw.Write((byte)'I'); bw.Write((ushort)42); bw.Write(8u);
    bw.Write((ushort)entries.Count);
    foreach (var (tag, type, count, value) in entries) { bw.Write(tag); bw.Write(type); bw.Write(count); bw.Write(value); }
    bw.Write(0u);
    bw.Write(U16(8, 8, 8, 0));
    bw.Write(U32((uint)(dpi * 100), 100)); bw.Write(U32((uint)(dpi * 100), 100));
    bw.Write(jpg);
}

sealed class TiffFileCount
{
    public int Count { get; }
    public TiffFileCount(string path) { using var f = TiffFile.Open(path); Count = f.Pages.Count; }
}
