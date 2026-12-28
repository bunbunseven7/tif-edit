using System.IO;
using BitMiracle.LibTiff.Classic;

namespace TifEdit.Core;

/// <summary>1ページの情報。保存時は色・bit数・dpi・圧縮をこの値のまま書き戻す。</summary>
public sealed class PageInfo
{
    public int Directory { get; init; }
    public int Width { get; internal set; }
    public int Height { get; internal set; }
    public PixelKind? Kind { get; init; }          // null は編集できない形式（表示のみ）
    public string? UnsupportedReason { get; init; }
    public Photometric Photometric { get; init; }
    public int BitsPerSample { get; init; }
    public int SamplesPerPixel { get; init; }
    public Compression Compression { get; init; }
    public bool HasResolution { get; init; }
    public float XRes { get; internal set; }
    public float YRes { get; internal set; }
    public ResUnit ResUnit { get; init; }
    public FillOrder FillOrder { get; init; } = FillOrder.MSB2LSB;
    public int Group3Options { get; init; }
    public int Group4Options { get; init; }
    public int Predictor { get; init; } = 1;
    public int Orientation { get; init; } = 1;
    public int RowsPerStrip { get; internal set; }
    public bool IsTiled { get; init; }
    public byte[]? Icc { get; init; }
    /// <summary>色以外の追加の値（透明度など）の数。8bit×4 の RGB＋α など。</summary>
    public int ExtraSamples { get; init; }
    public short[] ExtraSampleTypes { get; init; } = Array.Empty<short>();
    /// <summary>古い形式のJPEG（6）など、行ごとに読めないためカラーとしてまとめて読む。</summary>
    public bool DecodeViaRgba { get; init; }
    public Dictionary<TiffTag, string> TextTags { get; init; } = new();
    public List<string> OtherInfo { get; init; } = new();

    public bool Editable => Kind != null;

    /// <summary>90°回したページの情報（縦横の画素数と dpi を入れ替える）。</summary>
    public PageInfo Turned()
    {
        var c = (PageInfo)MemberwiseClone();
        (c.Width, c.Height) = (Height, Width);
        (c.XRes, c.YRes) = (YRes, XRes);
        c.RowsPerStrip = 0;   // 元の帯の高さは使わない
        return c;
    }

    /// <summary>dpi（インチあたり）。不明なときは 200 とみなす。</summary>
    public double XDpi => !HasResolution || XRes <= 0 ? 200 : ResUnit == ResUnit.CENTIMETER ? XRes * 2.54 : XRes;
    public double YDpi => !HasResolution || YRes <= 0 ? 200 : ResUnit == ResUnit.CENTIMETER ? YRes * 2.54 : YRes;
    public double WidthMm => Width / XDpi * 25.4;
    public double HeightMm => Height / YDpi * 25.4;

    public string ColorLabel => Kind switch
    {
        PixelKind.Bilevel => "白黒",
        PixelKind.Gray8 => "グレー",
        PixelKind.Rgb8 => "カラー",
        _ => Photometric switch
        {
            Photometric.SEPARATED => "CMYK",
            Photometric.PALETTE => "パレット",
            _ => $"{BitsPerSample}bit×{SamplesPerPixel}",
        },
    };

    public string DpiLabel => !HasResolution ? "dpi 不明"
        : $"{Math.Round(XDpi):0} × {Math.Round(YDpi):0} dpi";

    public string CompressionLabel => TiffFile.CompressionName(Compression);

    public string PaperLabel
    {
        get
        {
            if (!HasResolution) return "用紙 不明";
            double w = Math.Min(WidthMm, HeightMm), h = Math.Max(WidthMm, HeightMm);
            foreach (var (name, pw, ph) in Papers)
                if (Math.Abs(w - pw) <= 6 && Math.Abs(h - ph) <= 6) return name;
            return $"{WidthMm:0}×{HeightMm:0}mm";
        }
    }

    static readonly (string, double, double)[] Papers =
    {
        ("A3", 297, 420), ("A4", 210, 297), ("A5", 148, 210), ("B4", 257, 364), ("B5", 182, 257), ("レター", 216, 279),
    };
}

/// <summary>TIFファイルの読み込みと書き出し。読み込み中はファイルを開いたままにし、他の人の上書きを防ぐ。</summary>
public sealed class TiffFile : IDisposable
{
    static readonly TiffTag[] TextTagList =
    {
        TiffTag.DOCUMENTNAME, TiffTag.IMAGEDESCRIPTION, TiffTag.PAGENAME, TiffTag.ARTIST, TiffTag.COPYRIGHT,
        TiffTag.MAKE, TiffTag.MODEL, TiffTag.SOFTWARE, TiffTag.DATETIME, TiffTag.HOSTCOMPUTER,
    };

    public static string TextTagName(TiffTag t) => t switch
    {
        TiffTag.DOCUMENTNAME => "文書名",
        TiffTag.IMAGEDESCRIPTION => "説明",
        TiffTag.PAGENAME => "ページ名",
        TiffTag.ARTIST => "作成者",
        TiffTag.COPYRIGHT => "著作権",
        TiffTag.MAKE => "機器のメーカー",
        TiffTag.MODEL => "機器の型番",
        TiffTag.SOFTWARE => "作成ソフト",
        TiffTag.DATETIME => "日時",
        TiffTag.HOSTCOMPUTER => "コンピューター名",
        _ => t.ToString(),
    };

    static readonly HashSet<Compression> Writable = new()
    {
        Compression.NONE, Compression.CCITTRLE, Compression.CCITTFAX3, Compression.CCITTFAX4, Compression.LZW,
        Compression.JPEG, Compression.ADOBE_DEFLATE, Compression.DEFLATE, Compression.PACKBITS,
        Compression.OJPEG,   // 古い形式のJPEG。保存は新しい形式のJPEG（またはLZW）にする
    };

    public static string CompressionName(Compression c) => c switch
    {
        Compression.NONE => "圧縮なし",
        Compression.CCITTRLE => "CCITT RLE圧縮",
        Compression.CCITTFAX3 => "G3圧縮",
        Compression.CCITTFAX4 => "G4圧縮",
        Compression.LZW => "LZW圧縮",
        Compression.OJPEG => "JPEG圧縮（旧形式）",
        Compression.JPEG => "JPEG圧縮",
        Compression.ADOBE_DEFLATE or Compression.DEFLATE => "ZIP圧縮",
        Compression.PACKBITS => "PackBits圧縮",
        _ => $"圧縮{(int)c}",
    };

    readonly object _lock = new();
    FileStream? _stream;
    Tiff? _tif;

    public string Path { get; private set; }
    public IReadOnlyList<PageInfo> Pages { get; private set; } = Array.Empty<PageInfo>();
    public DateTime OpenedWriteTimeUtc { get; private set; }
    public long OpenedLength { get; private set; }
    /// <summary>ファイル全体として編集できない理由（レイヤーつきなど）。null なら編集できる。</summary>
    public string? FileUnsupportedReason { get; private set; }
    public bool Editable => FileUnsupportedReason == null && Pages.All(p => p.Editable);
    public string? UnsupportedReason => FileUnsupportedReason ?? Pages.FirstOrDefault(p => !p.Editable)?.UnsupportedReason;
    public bool IsJpeg => Pages.Any(p => p.Compression is Compression.JPEG or Compression.OJPEG);
    public bool HasOldJpeg => Pages.Any(p => p.Compression == Compression.OJPEG);

    static TiffFile() => Tiff.SetErrorHandler(new QuietErrorHandler());

    TiffFile(string path) => Path = path;

    public static TiffFile Open(string path)
    {
        var f = new TiffFile(path);
        try
        {
            f.OpenHandle();
            f.ReadInfo();
            return f;
        }
        catch
        {
            f.Dispose();
            throw;
        }
    }

    void OpenHandle()
    {
        // 他の人の書き込み・削除は許さない（開いている間に上書きされないように）
        _stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        var fi = new FileInfo(Path);
        OpenedWriteTimeUtc = fi.LastWriteTimeUtc;
        OpenedLength = fi.Length;
        _tif = Tiff.ClientOpen(System.IO.Path.GetFileName(Path), "r", _stream, new TiffStream())
               ?? throw new InvalidDataException("TIFとして読み込めませんでした。");
    }

    /// <summary>保存のため、ファイルを一時的に手放す。</summary>
    public void ReleaseHandle()
    {
        lock (_lock)
        {
            _tif?.Dispose();
            _tif = null;
            _stream?.Dispose();
            _stream = null;
        }
    }

    /// <summary>保存後に、新しいファイルを開き直す。</summary>
    public void Reopen(string path)
    {
        lock (_lock)
        {
            ReleaseHandle();
            Path = path;
            OpenHandle();
            ReadInfo();
        }
    }

    void ReadInfo()
    {
        var tif = _tif!;
        var pages = new List<PageInfo>();
        FileUnsupportedReason = null;
        int n = tif.NumberOfDirectories();
        for (int d = 0; d < n; d++)
        {
            if (!tif.SetDirectory((short)d)) break;
            var sft = tif.GetField(TiffTag.SUBFILETYPE);
            int subType = sft != null ? sft[0].ToInt() : 0;
            // 縮小画像（サムネイル）などはページとして扱わない。保存時に削除される
            if ((subType & ((int)FileType.REDUCEDIMAGE | (int)FileType.MASK)) != 0) continue;
            pages.Add(ReadPageInfo(tif, d));
            if (tif.GetField((TiffTag)37724) != null)
                FileUnsupportedReason = "レイヤーの情報を含むため、編集できません。";
        }
        if (pages.Count == 0) throw new InvalidDataException("ページが見つかりませんでした。");
        Pages = pages;
    }

    static int GetInt(Tiff tif, TiffTag tag, int def)
    {
        var v = tif.GetField(tag);
        return v != null && v.Length > 0 ? v[0].ToInt() : def;
    }

    static PageInfo ReadPageInfo(Tiff tif, int dir)
    {
        int w = GetInt(tif, TiffTag.IMAGEWIDTH, 0);
        int h = GetInt(tif, TiffTag.IMAGELENGTH, 0);
        int bps = GetInt(tif, TiffTag.BITSPERSAMPLE, 1);
        int spp = GetInt(tif, TiffTag.SAMPLESPERPIXEL, 1);
        var pm = (Photometric)GetInt(tif, TiffTag.PHOTOMETRIC, (int)Photometric.MINISWHITE);
        var comp = (Compression)GetInt(tif, TiffTag.COMPRESSION, (int)Compression.NONE);
        var planar = (PlanarConfig)GetInt(tif, TiffTag.PLANARCONFIG, (int)PlanarConfig.CONTIG);
        var xr = tif.GetField(TiffTag.XRESOLUTION);
        var yr = tif.GetField(TiffTag.YRESOLUTION);
        var ru = (ResUnit)GetInt(tif, TiffTag.RESOLUTIONUNIT, (int)ResUnit.INCH);
        bool hasRes = xr != null && yr != null && ru != ResUnit.NONE && xr[0].ToFloat() > 0 && yr[0].ToFloat() > 0;

        var text = new Dictionary<TiffTag, string>();
        foreach (var t in TextTagList)
        {
            var v = tif.GetField(t);
            if (v == null || v.Length == 0) continue;
            var s = v[0].ToString()?.Trim('\0', ' ');
            if (!string.IsNullOrEmpty(s)) text[t] = s;
        }
        var other = new List<string>();
        if (tif.GetField(TiffTag.XMLPACKET) != null) other.Add("XMP");
        if (tif.GetField(TiffTag.RICHTIFFIPTC) != null) other.Add("IPTC");
        if (tif.GetField(TiffTag.PHOTOSHOP) != null) other.Add("Photoshop");
        if (tif.GetField(TiffTag.EXIFIFD) != null) other.Add("Exif");
        if (tif.GetField(TiffTag.SUBIFD) != null) other.Add("縮小画像");

        byte[]? icc = null;
        var iccField = tif.GetField(TiffTag.ICCPROFILE);
        if (iccField != null && iccField.Length >= 2) icc = iccField[1].GetBytes();

        string? reason = null;
        PixelKind? kind = null;
        int extra = 0;
        short[] extraTypes = Array.Empty<short>();
        bool viaRgba = false;
        bool gray = pm is Photometric.MINISWHITE or Photometric.MINISBLACK;
        if (w <= 0 || h <= 0) reason = "画像の大きさが読み取れません。";
        else if (planar != PlanarConfig.CONTIG && spp > 1) reason = "色ごとに分かれた形式（planar）のため、編集できません。";
        else if (!Writable.Contains(comp)) reason = $"{CompressionName(comp)}（{(int)comp}）は保存に対応していないため、編集できません。";
        else if (comp == Compression.OJPEG)
        {
            // 古い形式のJPEG：まとめてカラーで読み、保存は新しい形式で書く
            if (bps == 8 && spp == 1 && gray) kind = PixelKind.Gray8;
            else if (bps == 8 && spp == 3 && pm is Photometric.YCBCR or Photometric.RGB) kind = PixelKind.Rgb8;
            else reason = $"この古い形式のJPEG（{bps}bit×{spp}）は編集できません。";
            viaRgba = kind != null;
        }
        else if (spp == 1 && bps == 1 && gray) kind = PixelKind.Bilevel;
        else if (spp == 1 && bps == 8 && gray) kind = PixelKind.Gray8;
        else if (spp == 3 && bps == 8 && (pm == Photometric.RGB || (pm == Photometric.YCBCR && comp == Compression.JPEG))) kind = PixelKind.Rgb8;
        else if (bps == 8 && comp != Compression.JPEG && ((gray && spp >= 2) || (pm == Photometric.RGB && spp >= 4)))
        {
            // 色＋透明度など（8bit×4 の RGB＋α、8bit×2 のグレー＋α）
            kind = gray ? PixelKind.Gray8 : PixelKind.Rgb8;
            extra = spp - (gray ? 1 : 3);
            var es = tif.GetField(TiffTag.EXTRASAMPLES);
            if (es != null && es.Length >= 2 && es[1].ToShortArray() is { } arr) extraTypes = arr;
        }
        else if (pm == Photometric.SEPARATED) reason = "CMYKの画像は、まだ編集できません（第3段階で対応予定）。";
        else if (pm == Photometric.PALETTE) reason = "パレット形式の画像は編集できません。";
        else if (bps == 16) reason = "16bitの画像は、まだ編集できません（第2段階で対応予定）。";
        else reason = $"この画像の形式（{bps}bit×{spp}）は編集できません。";

        if (kind != PixelKind.Bilevel && comp is Compression.CCITTFAX3 or Compression.CCITTFAX4 or Compression.CCITTRLE)
        {
            kind = null;
            reason ??= "白黒以外のFAX圧縮は編集できません。";
        }

        return new PageInfo
        {
            Directory = dir,
            Width = w,
            Height = h,
            Kind = kind,
            UnsupportedReason = reason,
            Photometric = pm,
            BitsPerSample = bps,
            SamplesPerPixel = spp,
            Compression = comp,
            HasResolution = hasRes,
            XRes = xr?[0].ToFloat() ?? 0,
            YRes = yr?[0].ToFloat() ?? 0,
            ResUnit = ru,
            FillOrder = (FillOrder)GetInt(tif, TiffTag.FILLORDER, (int)FillOrder.MSB2LSB),
            Group3Options = GetInt(tif, TiffTag.GROUP3OPTIONS, 0),
            Group4Options = GetInt(tif, TiffTag.GROUP4OPTIONS, 0),
            Predictor = GetInt(tif, TiffTag.PREDICTOR, 1),
            Orientation = GetInt(tif, TiffTag.ORIENTATION, 1),
            RowsPerStrip = tif.IsTiled() ? 0 : GetInt(tif, TiffTag.ROWSPERSTRIP, h),
            IsTiled = tif.IsTiled(),
            Icc = icc,
            ExtraSamples = extra,
            ExtraSampleTypes = extraTypes,
            DecodeViaRgba = viaRgba,
            TextTags = text,
            OtherInfo = other,
        };
    }

    // ---------------------------------------------------------------- 読み込み

    /// <summary>ページの画素を読み込む。編集できない形式はカラーにして返す（表示・印刷用）。</summary>
    public PageBuffer Decode(int pageIndex, CancellationToken ct = default)
    {
        var p = Pages[pageIndex];
        lock (_lock)
        {
            var tif = _tif ?? throw new InvalidOperationException("ファイルが閉じられています。");
            if (!tif.SetDirectory((short)p.Directory)) throw new InvalidDataException("ページを読み込めませんでした。");
            if (p.Kind == null) return DecodeRgba(tif, p);
            if (p.DecodeViaRgba)
            {
                var rgb = DecodeRgba(tif, p);
                return p.Kind == PixelKind.Gray8 ? rgb.ToGray() : rgb;
            }
            if (p.Compression == Compression.JPEG && p.Photometric == Photometric.YCBCR)
                tif.SetField(TiffTag.JPEGCOLORMODE, JpegColorMode.RGB);

            var buf = new PageBuffer(p.Width, p.Height, p.Kind.Value);
            if (!p.IsTiled)
            {
                var line = new byte[tif.ScanlineSize()];
                for (int y = 0; y < p.Height; y++)
                {
                    if ((y & 255) == 0) ct.ThrowIfCancellationRequested();
                    if (!tif.ReadScanline(line, y)) throw new InvalidDataException($"{y + 1}行目を読み込めませんでした。");
                    ConvertIn(p, line, 0, buf, 0, y, p.Width);
                }
            }
            else
            {
                int tw = GetInt(tif, TiffTag.TILEWIDTH, 0), th = GetInt(tif, TiffTag.TILELENGTH, 0);
                var tile = new byte[tif.TileSize()];
                int rowSize = tif.TileRowSize();
                for (int ty = 0; ty < p.Height; ty += th)
                {
                    ct.ThrowIfCancellationRequested();
                    for (int tx = 0; tx < p.Width; tx += tw)
                    {
                        if (tif.ReadTile(tile, 0, tx, ty, 0, 0) < 0) throw new InvalidDataException("タイルを読み込めませんでした。");
                        int cw = Math.Min(tw, p.Width - tx), ch = Math.Min(th, p.Height - ty);
                        for (int r = 0; r < ch; r++)
                            ConvertIn(p, tile, r * rowSize, buf, tx, ty + r, cw);
                    }
                }
            }
            return buf;
        }
    }

    static PageBuffer DecodeRgba(Tiff tif, PageInfo p)
    {
        var raster = new int[checked(p.Width * p.Height)];
        if (!tif.ReadRGBAImageOriented(p.Width, p.Height, raster, Orientation.TOPLEFT))
            throw new InvalidDataException("この形式の画像は表示できません。");
        var buf = new PageBuffer(p.Width, p.Height, PixelKind.Rgb8);
        var d = buf.Data;
        for (int i = 0, j = 0; i < raster.Length; i++, j += 3)
        {
            int v = raster[i];
            int a = Tiff.GetA(v);
            int r = Tiff.GetR(v), g = Tiff.GetG(v), b = Tiff.GetB(v);
            if (a < 255) { r = (r * a + 255 * (255 - a)) / 255; g = (g * a + 255 * (255 - a)) / 255; b = (b * a + 255 * (255 - a)) / 255; }
            d[j] = (byte)r; d[j + 1] = (byte)g; d[j + 2] = (byte)b;
        }
        return buf;
    }

    static void ConvertIn(PageInfo p, byte[] src, int srcOff, PageBuffer buf, int x0, int y, int count)
    {
        var d = buf.Data;
        int o = y * buf.Stride + x0 * buf.Bpp;
        switch (buf.Kind)
        {
            case PixelKind.Bilevel:
                bool oneIsWhite = p.Photometric == Photometric.MINISBLACK;
                for (int i = 0; i < count; i++)
                {
                    int bit = (src[srcOff + (i >> 3)] >> (7 - (i & 7))) & 1;
                    d[o + i] = (bit == 1) == oneIsWhite ? (byte)255 : (byte)0;
                }
                break;
            case PixelKind.Gray8 when p.ExtraSamples > 0:
            case PixelKind.Rgb8 when p.ExtraSamples > 0:
                ConvertInExtra(p, src, srcOff, d, o, count, buf.Bpp);
                break;
            case PixelKind.Gray8:
                if (p.Photometric == Photometric.MINISWHITE)
                    for (int i = 0; i < count; i++) d[o + i] = (byte)(255 - src[srcOff + i]);
                else Buffer.BlockCopy(src, srcOff, d, o, count);
                break;
            case PixelKind.Rgb8:
                Buffer.BlockCopy(src, srcOff, d, o, count * 3);
                break;
        }
    }

    /// <summary>色＋追加の値（透明度など）の行。透明度があれば白い紙の上に重ねた色にする（表示と同じ見た目）。</summary>
    static void ConvertInExtra(PageInfo p, byte[] src, int srcOff, byte[] d, int o, int count, int bpp)
    {
        int spp = p.SamplesPerPixel;
        int alphaType = p.ExtraSampleTypes.Length > 0 ? p.ExtraSampleTypes[0] : 0; // 0=不明 1=乗算済みα 2=α
        bool invert = p.Photometric == Photometric.MINISWHITE;
        for (int i = 0; i < count; i++)
        {
            int s = srcOff + i * spp;
            int a = src[s + bpp];
            for (int c = 0; c < bpp; c++)
            {
                int v = invert ? 255 - src[s + c] : src[s + c];
                if (alphaType == 1) v = Math.Min(255, v + 255 - a);
                else if (alphaType == 2) v = (v * a + 255 * (255 - a) + 127) / 255;
                d[o + i * bpp + c] = (byte)v;
            }
        }
    }

    static void ConvertOut(OutputFormat f, PageBuffer buf, int y, byte[] dst)
    {
        var d = buf.Data;
        int o = y * buf.Stride;
        int w = buf.Width;
        if (f.Extra > 0)
        {
            // 追加の値（透明度など）は「不透明」で書く。見た目は読み込んだときと同じ
            int bpp = buf.Bpp, spp = bpp + f.Extra;
            bool inv = f.Photometric == Photometric.MINISWHITE;
            for (int i = 0; i < w; i++)
            {
                int s = o + i * bpp, t = i * spp;
                for (int c = 0; c < bpp; c++) dst[t + c] = inv ? (byte)(255 - d[s + c]) : d[s + c];
                for (int e = 0; e < f.Extra; e++) dst[t + bpp + e] = 255;
            }
            return;
        }
        switch (buf.Kind)
        {
            case PixelKind.Bilevel:
                Array.Clear(dst);
                bool oneIsWhite = f.Photometric == Photometric.MINISBLACK;
                for (int i = 0; i < w; i++)
                {
                    bool white = d[o + i] >= 128;
                    if (white == oneIsWhite) dst[i >> 3] |= (byte)(0x80 >> (i & 7));
                }
                break;
            case PixelKind.Gray8:
                if (f.Photometric == Photometric.MINISWHITE)
                    for (int i = 0; i < w; i++) dst[i] = (byte)(255 - d[o + i]);
                else Buffer.BlockCopy(d, o, dst, 0, w);
                break;
            case PixelKind.Rgb8:
                Buffer.BlockCopy(d, o, dst, 0, w * 3);
                break;
        }
    }

    /// <summary>保存するときの形式。元の形式のままにし、書けないものだけ置き換える。</summary>
    public readonly record struct OutputFormat(PixelKind Kind, Compression Compression, Photometric Photometric, int Extra, bool KindChanged);

    public static OutputFormat PlanOutput(PageInfo p, PixelKind kind, SaveOptions opt)
    {
        bool changed = kind != p.Kind;
        var comp = p.Compression;
        if (comp == Compression.OJPEG) comp = Compression.JPEG;              // 古い形式のJPEGは書けない
        if (comp == Compression.JPEG && opt.JpegAsLzw) comp = Compression.LZW;
        if (kind != PixelKind.Bilevel && comp is Compression.CCITTFAX3 or Compression.CCITTFAX4 or Compression.CCITTRLE)
            comp = Compression.LZW;                                          // 白黒→カラーにしたページ
        var pm = kind switch
        {
            PixelKind.Rgb8 => comp == Compression.JPEG ? Photometric.YCBCR : Photometric.RGB,
            _ => changed || p.Photometric is not (Photometric.MINISWHITE or Photometric.MINISBLACK) ? Photometric.MINISBLACK : p.Photometric,
        };
        int extra = changed || comp == Compression.JPEG ? 0 : p.ExtraSamples;
        return new OutputFormat(kind, comp, pm, extra, changed);
    }

    // ---------------------------------------------------------------- 書き出し

    /// <summary>
    /// 全ページを新しいファイルに書き出す（古い画像データ・縮小画像は持ち込まない）。
    /// getPage は保存する画素（編集後）を返す。
    /// </summary>
    public void WriteAll(string outPath, SaveOptions opt, Func<int, PageBuffer> getPage, Action<int>? progress, CancellationToken ct,
                         Func<int, PageInfo>? getInfo = null)
    {
        using var outTif = Tiff.Open(outPath, "w") ?? throw new IOException("保存用のファイルを作れませんでした。");
        int n = Pages.Count;
        for (int i = 0; i < n; i++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke(i);
            var p = getInfo?.Invoke(i) ?? Pages[i];
            var buf = getPage(i);
            WritePage(outTif, p, buf, i, n, opt);
            if (!outTif.WriteDirectory()) throw new IOException($"{i + 1}ページ目を書き込めませんでした。");
        }
        progress?.Invoke(n);
    }

    static void WritePage(Tiff t, PageInfo p, PageBuffer buf, int index, int count, SaveOptions opt)
    {
        var f = PlanOutput(p, buf.Kind, opt);
        var comp = f.Compression;
        var kind = buf.Kind;
        bool wasJpeg = p.Compression is Compression.JPEG or Compression.OJPEG;

        t.SetField(TiffTag.IMAGEWIDTH, buf.Width);
        t.SetField(TiffTag.IMAGELENGTH, buf.Height);
        t.SetField(TiffTag.PLANARCONFIG, PlanarConfig.CONTIG);
        if (count > 1)
        {
            t.SetField(TiffTag.SUBFILETYPE, FileType.PAGE);
            t.SetField(TiffTag.PAGENUMBER, index, count);
        }
        if (p.HasResolution)
        {
            t.SetField(TiffTag.XRESOLUTION, p.XRes);
            t.SetField(TiffTag.YRESOLUTION, p.YRes);
            t.SetField(TiffTag.RESOLUTIONUNIT, p.ResUnit);
        }
        if (p.Orientation != 1) t.SetField(TiffTag.ORIENTATION, (Orientation)p.Orientation);

        switch (kind)
        {
            case PixelKind.Bilevel:
                t.SetField(TiffTag.BITSPERSAMPLE, 1);
                t.SetField(TiffTag.SAMPLESPERPIXEL, 1);
                t.SetField(TiffTag.PHOTOMETRIC, f.Photometric);
                if (p.FillOrder == FillOrder.LSB2MSB) t.SetField(TiffTag.FILLORDER, FillOrder.LSB2MSB);
                break;
            case PixelKind.Gray8:
                t.SetField(TiffTag.BITSPERSAMPLE, 8);
                t.SetField(TiffTag.SAMPLESPERPIXEL, 1 + f.Extra);
                t.SetField(TiffTag.PHOTOMETRIC, f.Photometric);
                break;
            case PixelKind.Rgb8:
                t.SetField(TiffTag.BITSPERSAMPLE, 8);
                t.SetField(TiffTag.SAMPLESPERPIXEL, 3 + f.Extra);
                t.SetField(TiffTag.PHOTOMETRIC, f.Photometric);
                break;
        }
        if (f.Extra > 0)
        {
            var types = new short[f.Extra];
            for (int e = 0; e < f.Extra; e++) types[e] = e < p.ExtraSampleTypes.Length ? p.ExtraSampleTypes[e] : (short)0;
            t.SetField(TiffTag.EXTRASAMPLES, f.Extra, types);
        }

        t.SetField(TiffTag.COMPRESSION, comp);
        int rows;
        switch (comp)
        {
            case Compression.CCITTFAX3:
                t.SetField(TiffTag.GROUP3OPTIONS, p.Group3Options);
                rows = p.RowsPerStrip > 0 ? Math.Min(p.RowsPerStrip, buf.Height) : buf.Height;
                break;
            case Compression.CCITTFAX4:
                if (p.Group4Options != 0) t.SetField(TiffTag.GROUP4OPTIONS, p.Group4Options);
                rows = p.RowsPerStrip > 0 ? Math.Min(p.RowsPerStrip, buf.Height) : buf.Height;
                break;
            case Compression.JPEG:
                t.SetField(TiffTag.JPEGQUALITY, opt.JpegQuality);
                if (kind == PixelKind.Rgb8) t.SetField(TiffTag.JPEGCOLORMODE, JpegColorMode.RGB);
                rows = 16 * Math.Max(1, (p.RowsPerStrip > 0 && !f.KindChanged ? Math.Min(p.RowsPerStrip, 512) : 64) / 16);
                break;
            case Compression.LZW:
            case Compression.ADOBE_DEFLATE:
            case Compression.DEFLATE:
                if (kind != PixelKind.Bilevel && (p.Predictor == 2 || wasJpeg || f.KindChanged))
                    t.SetField(TiffTag.PREDICTOR, BitMiracle.LibTiff.Classic.Predictor.HORIZONTAL);
                rows = p.RowsPerStrip > 0 && !f.KindChanged && !wasJpeg ? Math.Min(p.RowsPerStrip, buf.Height) : t.DefaultStripSize(0);
                break;
            default:
                rows = p.RowsPerStrip > 0 && !f.KindChanged && !wasJpeg ? Math.Min(p.RowsPerStrip, buf.Height) : t.DefaultStripSize(0);
                break;
        }
        t.SetField(TiffTag.ROWSPERSTRIP, Math.Max(1, rows));

        if (p.Icc != null && kind == PixelKind.Rgb8 && !f.KindChanged) t.SetField(TiffTag.ICCPROFILE, p.Icc.Length, p.Icc);
        if (!opt.RemoveMetadata)
            foreach (var (tag, value) in p.TextTags)
                t.SetField(tag, value);

        var line = new byte[kind == PixelKind.Bilevel ? (buf.Width + 7) / 8 : buf.Width * (buf.Bpp + f.Extra)];
        for (int y = 0; y < buf.Height; y++)
        {
            ConvertOut(f, buf, y, line);
            if (!t.WriteScanline(line, y)) throw new IOException($"{index + 1}ページ目の{y + 1}行目を書き込めませんでした。");
        }
    }

    public void Dispose() => ReleaseHandle();

    sealed class QuietErrorHandler : TiffErrorHandler
    {
        // 画像の内容は記録しない。メッセージだけをログに残す
        public override void WarningHandler(Tiff tif, string method, string format, params object[] args) { }
        public override void WarningHandlerExt(Tiff tif, object clientData, string method, string format, params object[] args) { }
        public override void ErrorHandler(Tiff tif, string method, string format, params object[] args)
            => Log.Warn($"LibTiff {method}: {SafeFormat(format, args)}");
        public override void ErrorHandlerExt(Tiff tif, object clientData, string method, string format, params object[] args) { }
        static string SafeFormat(string f, object[] a) { try { return string.Format(f, a); } catch { return f; } }
    }
}

public sealed class SaveOptions
{
    public bool RemoveMetadata { get; init; } = true;
    public bool JpegAsLzw { get; init; } = true;
    public int JpegQuality { get; init; } = 90;
}
