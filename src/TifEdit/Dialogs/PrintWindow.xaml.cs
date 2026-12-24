using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TifEdit.Core;

namespace TifEdit.Dialogs;

public partial class PrintWindow : Window
{
    readonly EditSession _s;
    readonly int _currentPage;
    int _previewPos;
    readonly Dictionary<int, BitmapSource> _previewCache = new();
    readonly Dictionary<string, Rect> _imageableCache = new();
    int _previewRequest;

    // 用紙の大きさ（インチ、縦長）
    static readonly Dictionary<string, (double w, double h, PageMediaSizeName name)> Papers = new()
    {
        ["A4"] = (210 / 25.4, 297 / 25.4, PageMediaSizeName.ISOA4),
        ["A3"] = (297 / 25.4, 420 / 25.4, PageMediaSizeName.ISOA3),
    };

    public PrintWindow(EditSession s, int currentPage)
    {
        InitializeComponent();
        _s = s;
        _currentPage = currentPage;
        Title = $"印刷 - {System.IO.Path.GetFileName(s.File.Path)}";
        int n = s.File.Pages.Count;
        PagesAll.Content = $"すべて（{n}ページ）";

        // A3の書類ならA3を初めに選ぶ
        if (s.File.Pages[currentPage].PaperLabel == "A3") PaperBox.SelectedIndex = 1;

        try
        {
            using var server = new LocalPrintServer();
            var queues = server.GetPrintQueues(new[] { EnumeratedPrintQueueTypes.Local, EnumeratedPrintQueueTypes.Connections }).ToList();
            _queues = queues;
            PrinterBox.ItemsSource = queues.Select(q => q.FullName).ToList();
            var def = LocalPrintServer.GetDefaultPrintQueue();
            PrinterBox.SelectedIndex = Math.Max(0, queues.FindIndex(q => q.FullName == def.FullName));
        }
        catch (Exception ex)
        {
            Log.Warn("プリンター一覧を取得できない: " + ex.Message);
        }
        if (PrinterBox.Items.Count == 0) ShowError("使えるプリンターが見つかりません。");

        Loaded += (_, _) => Refresh();
    }

    List<PrintQueue> _queues = new();
    PrintQueue? Queue => PrinterBox.SelectedIndex >= 0 && PrinterBox.SelectedIndex < _queues.Count ? _queues[PrinterBox.SelectedIndex] : null;
    string PaperName => (PaperBox.SelectedItem as ComboBoxItem)?.Content as string ?? "A4";

    // ---------------------------------------------------------------- 対象ページ

    List<int>? SelectedPages(out string? error)
    {
        error = null;
        int n = _s.File.Pages.Count;
        if (PagesAll.IsChecked == true) return Enumerable.Range(0, n).ToList();
        if (PagesCurrent.IsChecked == true) return new List<int> { _currentPage };
        var text = RangeBox.Text.Trim().Replace('－', '-').Replace('ー', '-').Replace('〜', '-').Replace('~', '-').Replace('、', ',').Replace('，', ',');
        text = new string(text.Select(c => c is >= '０' and <= '９' ? (char)(c - '０' + '0') : c).ToArray());
        if (text.Length == 0) { error = "印刷するページを入力してください（例：1-3）。"; return null; }
        var list = new SortedSet<int>();
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var ab = part.Split('-', StringSplitOptions.TrimEntries);
            if (ab.Length == 1 && int.TryParse(ab[0], out int one)) { if (one < 1 || one > n) { error = $"ページは 1〜{n} で指定してください。"; return null; } list.Add(one - 1); }
            else if (ab.Length == 2 && int.TryParse(ab[0], out int a) && int.TryParse(ab[1], out int b) && a <= b)
            {
                if (a < 1 || b > n) { error = $"ページは 1〜{n} で指定してください。"; return null; }
                for (int i = a; i <= b; i++) list.Add(i - 1);
            }
            else { error = "ページの指定が読み取れません（例：1-3 や 1,3）。"; return null; }
        }
        return list.ToList();
    }

    int Copies => int.TryParse(new string(CopiesBox.Text.Select(c => c is >= '０' and <= '９' ? (char)(c - '０' + '0') : c).ToArray()), out int c) ? c : 0;

    // ---------------------------------------------------------------- レイアウト

    PrintTicket MakeTicket(PrintQueue q)
    {
        var (w, h, name) = Papers[PaperName];
        var t = new PrintTicket
        {
            PageMediaSize = new PageMediaSize(name, w * 96, h * 96),
            PageOrientation = PageOrientation.Portrait,
            CopyCount = Math.Max(1, Copies),
            Collation = Collation.Collated,
        };
        try { return q.MergeAndValidatePrintTicket(q.UserPrintTicket ?? q.DefaultPrintTicket, t).ValidatedPrintTicket; }
        catch { return t; }
    }

    /// <summary>印刷できる範囲（インチ）。プリンターから取れないときは周囲5mmとする。</summary>
    Rect Imageable()
    {
        var (pw, ph, _) = Papers[PaperName];
        var fallback = new Rect(0.2, 0.2, pw - 0.4, ph - 0.4);
        var q = Queue;
        if (q == null) return fallback;
        string key = q.FullName + "|" + PaperName;
        if (_imageableCache.TryGetValue(key, out var r)) return r;
        try
        {
            var area = q.GetPrintCapabilities(MakeTicket(q)).PageImageableArea;
            r = area == null ? fallback : new Rect(area.OriginWidth / 96, area.OriginHeight / 96, area.ExtentWidth / 96, area.ExtentHeight / 96);
            if (r.Width <= 1 || r.Height <= 1) r = fallback;
        }
        catch { r = fallback; }
        _imageableCache[key] = r;
        return r;
    }

    sealed record Layout(double PaperW, double PaperH, Rect Content, double Scale, bool Rotate, bool Overflow);

    /// <summary>用紙の上の配置（インチ）。向きが用紙と違うときは90度回す。</summary>
    Layout ComputeLayout(PageInfo p)
    {
        var (pw, ph, _) = Papers[PaperName];
        double iw = p.Width / p.XDpi, ih = p.Height / p.YDpi;
        bool rotate = (iw > ih * 1.02) != (pw > ph);
        double cw = rotate ? ih : iw, ch = rotate ? iw : ih;
        var area = Imageable();
        if (SizeFit.IsChecked == true)
        {
            double s = Math.Min(area.Width / cw, area.Height / ch);
            var rect = new Rect(area.X + (area.Width - cw * s) / 2, area.Y + (area.Height - ch * s) / 2, cw * s, ch * s);
            return new Layout(pw, ph, rect, s, rotate, false);
        }
        var r1 = new Rect((pw - cw) / 2, (ph - ch) / 2, cw, ch);
        bool overflow = cw > pw + 0.04 || ch > ph + 0.04;   // 用紙そのものより大きいとき
        return new Layout(pw, ph, r1, 1, rotate, overflow);
    }

    /// <summary>1ページ分の見た目。k は1インチあたりの大きさ（印刷では96）。</summary>
    static FrameworkElement BuildPage(BitmapSource bmp, Layout l, double k)
    {
        var canvas = new Canvas { Width = l.PaperW * k, Height = l.PaperH * k, Background = Brushes.White, ClipToBounds = true };
        double imgW = (l.Rotate ? l.Content.Height : l.Content.Width) * k;
        double imgH = (l.Rotate ? l.Content.Width : l.Content.Height) * k;
        var img = new Image { Source = bmp, Stretch = Stretch.Fill, Width = imgW, Height = imgH };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        if (l.Rotate) img.LayoutTransform = new RotateTransform(90);
        Canvas.SetLeft(img, l.Content.X * k);
        Canvas.SetTop(img, l.Content.Y * k);
        canvas.Children.Add(img);
        return canvas;
    }

    // ---------------------------------------------------------------- プレビュー

    void Option_Changed(object sender, RoutedEventArgs e) { if (IsLoaded) { _previewPos = 0; Refresh(); } }
    void Printer_Changed(object sender, SelectionChangedEventArgs e) { if (IsLoaded) Refresh(); }
    void Copies_Changed(object sender, TextChangedEventArgs e) { if (IsLoaded) Refresh(); }

    void Range_Changed(object sender, TextChangedEventArgs e)
    {
        RangePlaceholder.Visibility = RangeBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!IsLoaded) return;
        PagesRange.IsChecked = true;
        _previewPos = 0;
        Refresh();
    }

    void RangeBox_Focus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e) => PagesRange.IsChecked = true;

    void Prev_Click(object sender, RoutedEventArgs e) { _previewPos--; Refresh(); }
    void Next_Click(object sender, RoutedEventArgs e) { _previewPos++; Refresh(); }

    void ShowError(string? msg)
    {
        ErrorText.Text = msg ?? "";
        ErrorText.Visibility = msg == null ? Visibility.Collapsed : Visibility.Visible;
    }

    async void Refresh()
    {
        var pages = SelectedPages(out var err);
        if (err == null && Copies is < 1 or > 999) err = "部数は 1〜999 で入力してください。";
        if (err == null && Queue == null) err = "使えるプリンターが見つかりません。";
        ShowError(err);
        PrintButton.IsEnabled = err == null;
        if (pages == null || pages.Count == 0) { PreviewText.Text = ""; return; }

        _previewPos = Math.Clamp(_previewPos, 0, pages.Count - 1);
        PrevButton.IsEnabled = _previewPos > 0;
        NextButton.IsEnabled = _previewPos < pages.Count - 1;
        int page = pages[_previewPos];
        var info = _s.File.Pages[page];
        var l = ComputeLayout(info);
        string pct = $"{Math.Round(l.Scale * 100):0}%";
        PreviewText.Text = $"{_previewPos + 1} / {pages.Count}ページ　{PaperName}用紙に{pct}で印刷" +
                           (l.Overflow ? "（用紙より大きい部分は印刷されません）" : "");

        int req = ++_previewRequest;
        if (!_previewCache.TryGetValue(page, out var bmp))
        {
            PreviewLoading.Visibility = Visibility.Visible;
            try
            {
                bmp = await Task.Run(() =>
                {
                    var b = _s.PageForSave(page);
                    return Imaging.Downscale(b, info.XDpi, info.YDpi, 900, 900);
                });
                _previewCache[page] = bmp;
            }
            catch (Exception ex)
            {
                Log.Warn("プレビューを作れない: " + ex.Message);
                return;
            }
            finally { PreviewLoading.Visibility = Visibility.Collapsed; }
        }
        if (req != _previewRequest) return;
        PreviewHost.Content = BuildPage(bmp, l, 48);
    }

    // ---------------------------------------------------------------- 印刷

    void Print_Click(object sender, RoutedEventArgs e)
    {
        var pages = SelectedPages(out var err);
        var q = Queue;
        if (pages == null || q == null || err != null) return;
        BusyLayer.Visibility = Visibility.Visible;
        BusyText.Text = "印刷しています…";
        PrintButton.IsEnabled = false;
        // 処理中の表示を先に出す
        Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
        try
        {
            var ticket = MakeTicket(q);
            var writer = PrintQueue.CreateXpsDocumentWriter(q);
            writer.Write(new Paginator(this, pages), ticket);
            Log.Info($"印刷: {pages.Count}ページ × {Copies}部 {PaperName} {(SizeFit.IsChecked == true ? "合わせる" : "原寸")}");
            DialogResult = true;
        }
        catch (Exception ex)
        {
            Log.Error("印刷でエラー", ex);
            BusyLayer.Visibility = Visibility.Collapsed;
            PrintButton.IsEnabled = true;
            MessageDialog.Show(this, "印刷", "印刷できませんでした", "プリンターの電源や接続を確かめてください。\n" + ex.Message, "OK");
        }
    }

    sealed class Paginator : DocumentPaginator
    {
        readonly PrintWindow _w;
        readonly List<int> _pages;
        public Paginator(PrintWindow w, List<int> pages)
        {
            _w = w;
            _pages = pages;
            var (pw, ph, _) = Papers[w.PaperName];
            PageSize = new Size(pw * 96, ph * 96);
        }

        public override DocumentPage GetPage(int pageNumber)
        {
            int index = _pages[pageNumber];
            _w.BusyText.Text = $"印刷しています… {pageNumber + 1} / {_pages.Count}ページ";
            var info = _w._s.File.Pages[index];
            var buf = _w._s.PageForSave(index);
            var bmp = Imaging.ForPrint(buf, info.XDpi, info.YDpi);
            var visual = BuildPage(bmp, _w.ComputeLayout(info), 96);
            visual.Measure(PageSize);
            visual.Arrange(new Rect(PageSize));
            visual.UpdateLayout();
            return new DocumentPage(visual, PageSize, new Rect(PageSize), new Rect(PageSize));
        }

        public override bool IsPageCountValid => true;
        public override int PageCount => _pages.Count;
        public override Size PageSize { get; set; }
        public override IDocumentPaginatorSource? Source => null;
    }
}
