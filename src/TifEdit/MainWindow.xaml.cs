using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using TifEdit.Core;
using TifEdit.Dialogs;

namespace TifEdit;

public sealed class PageItem : INotifyPropertyChanged
{
    public int Index { get; init; }
    public string Number => (Index + 1).ToString();
    BitmapSource? _thumb;
    public BitmapSource? Thumb { get => _thumb; set { _thumb = value; Changed_(nameof(Thumb)); } }
    bool _changed;
    public bool Changed { get => _changed; set { _changed = value; Changed_(nameof(Changed)); } }
    public event PropertyChangedEventHandler? PropertyChanged;
    void Changed_(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

public partial class MainWindow : Window
{
    enum Tool { Eraser, Range, Auto, Text, Rect, Pen }
    static bool IsDrawTool(Tool t) => t is Tool.Text or Tool.Rect or Tool.Pen;

    EditSession? _s;
    WriteableBitmap? _bmp;
    readonly ObservableCollection<PageItem> _pages = new();
    CancellationTokenSource? _thumbCts;
    bool _busy;
    bool _closingAfterSave;

    // 表示
    double _zoom = 1;
    bool _fit = true;
    static readonly double[] ZoomSteps = { 0.1, 0.15, 0.2, 0.25, 0.33, 0.5, 0.58, 0.67, 0.75, 1, 1.25, 1.5, 2, 3, 4, 6, 8 };

    // 道具
    Tool _tool = Tool.Range;
    Tool _toolBeforeAuto = Tool.Range;
    bool _dragging;
    Point _dragStartPx;
    Point _lastErasePx;
    UndoManager.Recorder? _eraseRec;
    PixelRect _eraseArea;
    PixelRect? _selection;

    // 自動の汚れ取り
    bool _auto;
    readonly Dictionary<int, List<PixelRect>> _found = new();
    readonly Dictionary<int, HashSet<int>> _excluded = new();
    CancellationTokenSource? _autoCts;

    // 書き込む道具（色・太さは道具ごとに覚える）
    readonly Dictionary<Tool, Color> _inkColor = new()
    {
        [Tool.Pen] = Color.FromRgb(0xFF, 0xD4, 0x00),
        [Tool.Rect] = Color.FromRgb(0xDC, 0x26, 0x26),
        [Tool.Text] = Color.FromRgb(0x1D, 0x4E, 0xD8),
    };
    readonly Dictionary<Tool, double> _inkWidth = new() { [Tool.Pen] = 4, [Tool.Rect] = 1 };
    Color? _customColor;
    bool _syncing;
    List<Point>? _stroke;
    TextBox? _textBox;
    Border? _textGrip;
    Point _textOrigin;
    // 書き込んだ文字（あとで動かす・直すため）。その文字を書いた操作ごとに覚える。
    sealed record TextItem(int Page, string Text, Point Origin, double SizePt, bool Bold, Color Color, double LineSpacing, Rect Bounds);
    readonly Dictionary<UndoManager.Entry, TextItem> _textItems = new();
    /// <summary>文字を直した操作 → 直す前の文字を書いた操作。</summary>
    readonly Dictionary<UndoManager.Entry, UndoManager.Entry> _textReplaces = new();
    // 直している文字：元の操作と、画像から一時的に取り除いた記録
    UndoManager.Entry? _liftEntry;
    UndoManager.Recorder? _liftRec;
    // 文字を動かしているとき
    bool _movingText;
    Point _moveStartPx, _moveStartOrigin;

    public MainWindow()
    {
        InitializeComponent();
        PageList.ItemsSource = _pages;
        VersionText.Text = $"バージョン {AppPaths.ShortVersion}";
        BuildPalette();
        EraserSize_ValueChanged(this, null!);
        TextSize_ValueChanged(this, null!);
        TextLineSpacing_ValueChanged(this, null!);
        UpdateUi();
        Loaded += async (_, _) => await CheckUpdateAsync();
    }

    // ================================================================ ファイル

    public void OpenFromCommandLine(string path) => _ = OpenFileAsync(path);

    async void Open_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (!await ConfirmDiscardAsync()) return;
        var dlg = new OpenFileDialog
        {
            Title = "TIFファイルを開く",
            Filter = "TIF画像 (*.tif;*.tiff)|*.tif;*.tiff|すべてのファイル (*.*)|*.*",
        };
        if (_s != null) dlg.InitialDirectory = Path.GetDirectoryName(_s.File.Path);
        if (dlg.ShowDialog(this) == true) await OpenFileAsync(dlg.FileName, confirmed: true);
    }

    async Task OpenFileAsync(string path, bool confirmed = false)
    {
        if (_busy) return;
        if (!confirmed && !await ConfirmDiscardAsync()) return;
        SetBusy("読み込んでいます…");
        TiffFile? file = null;
        try
        {
            file = await Task.Run(() => TiffFile.Open(path));
        }
        catch (Exception ex)
        {
            SetBusy(null);
            Log.Error("ファイルを開けない", ex);
            string why = ex switch
            {
                FileNotFoundException => "ファイルが見つかりません。",
                UnauthorizedAccessException => "このファイルを開く権限がありません。",
                IOException io when (io.HResult & 0xFFFF) is 32 or 33 => "他のプログラムがこのファイルを書き込み中のため、開けません。",
                InvalidDataException => ex.Message,
                _ => "TIFとして読み込めませんでした。ファイルが壊れているか、対応していない形式です。",
            };
            MessageDialog.Show(this, "開く", "ファイルを開けませんでした", $"{Path.GetFileName(path)}\n{why}", "OK");
            return;
        }

        CloseSession();
        _s = new EditSession(file);
        Log.Info($"開く: {file.Pages.Count}ページ {file.Pages[0].ColorLabel} {file.Pages[0].CompressionLabel} 編集{(file.Editable ? "可" : "不可")}");
        _pages.Clear();
        for (int i = 0; i < file.Pages.Count; i++) _pages.Add(new PageItem { Index = i });
        _fit = true;
        _selection = null;
        SetBusy(null);
        if (!file.Editable && _tool != Tool.Range) ToolRange.IsChecked = true;
        await ShowPageAsync(0);
        StartThumbnails();
    }

    void CloseSession()
    {
        _thumbCts?.Cancel();
        CancelText();
        ExitAuto(apply: false);
        _textItems.Clear();
        _textReplaces.Clear();
        _s?.Dispose();
        _s = null;
        _bmp = null;
        PageImage.Source = null;
        _pages.Clear();
        UpdateUi();
    }

    /// <summary>未保存の変更があれば確認する。続けてよいなら true。</summary>
    async Task<bool> ConfirmDiscardAsync()
    {
        CommitText();
        if (_s == null || !_s.HasChanges) return true;
        int r = MessageDialog.ShowCore(this, "TIF編集", "変更が保存されていません",
            "保存しないと、消した内容はファイルに反映されません。", new[] { "保存しない", "キャンセル", "保存する" }, 2, 1);
        if (r == 0) return true;
        if (r == 2) return await SaveFlowAsync();
        return false;
    }

    async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_closingAfterSave) { CloseSession(); return; }
        if (_busy) { e.Cancel = true; return; }
        CommitText();
        if (_s != null && _s.HasChanges)
        {
            e.Cancel = true;
            if (await ConfirmDiscardAsync())
            {
                _closingAfterSave = true;
                Close();
            }
            return;
        }
        CloseSession();
    }

    void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    async void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
            await OpenFileAsync(files[0]);
    }

    // ================================================================ 保存

    async void Save_Click(object sender, RoutedEventArgs e) => await SaveFlowAsync();
    async void SaveAs_Click(object sender, RoutedEventArgs e) => await SaveAsFlowAsync();

    /// <summary>上書き保存（確認画面から別名保存も選べる）。保存できたら true。</summary>
    async Task<bool> SaveFlowAsync()
    {
        if (_s == null || _busy || !_s.Editable) return false;
        if (_auto) ExitAuto(apply: false);
        CommitText();
        var dlg = new SaveConfirmWindow(_s, null) { Owner = this };
        if (dlg.ShowDialog() != true) return false;
        if (dlg.Choice == SaveChoice.SaveAs) return await SaveAsFlowAsync();
        return await DoSaveAsync(_s.File.Path, dlg.Options);
    }

    async Task<bool> SaveAsFlowAsync()
    {
        if (_s == null || _busy || !_s.Editable) return false;
        if (_auto) ExitAuto(apply: false);
        CommitText();
        var cur = _s.File.Path;
        var sfd = new SaveFileDialog
        {
            Title = "別名で保存",
            Filter = "TIF画像 (*.tif)|*.tif",
            InitialDirectory = Path.GetDirectoryName(cur),
            FileName = Path.GetFileNameWithoutExtension(cur) + "_編集済み" + Path.GetExtension(cur),
            OverwritePrompt = true,
        };
        if (sfd.ShowDialog(this) != true) return false;
        var dlg = new SaveConfirmWindow(_s, sfd.FileName) { Owner = this };
        if (dlg.ShowDialog() != true) return false;
        return await DoSaveAsync(sfd.FileName, dlg.Options);
    }

    async Task<bool> DoSaveAsync(string target, SaveOptions opt)
    {
        var s = _s!;
        _thumbCts?.Cancel();
        int n = s.File.Pages.Count;
        SetBusy("保存しています…", 0, n);
        try
        {
            await Task.Run(() => Saver.Save(s, target, opt,
                i => Dispatcher.BeginInvoke(() => SetBusy($"保存しています… {Math.Min(i + 1, n)} / {n}ページ", i, n)),
                CancellationToken.None));
            Log.Info($"保存: {n}ページ 付加情報削除={opt.RemoveMetadata}");
            foreach (var p in _pages) p.Changed = false;
            _textItems.Clear();   // 保存した文字は画像の一部になり、もう直せない
            _textReplaces.Clear();
            SetBusy(null);
            UpdateUi();
            FlashStatus("保存しました");
            return true;
        }
        catch (SaveException ex)
        {
            Log.Warn("保存できない: " + ex.Message + (ex.InnerException != null ? " / " + ex.InnerException.Message : ""));
            SetBusy(null);
            MessageDialog.Show(this, "保存", "保存できませんでした", ex.Message, "OK");
            return false;
        }
        catch (Exception ex)
        {
            Log.Error("保存でエラー", ex);
            SetBusy(null);
            MessageDialog.Show(this, "保存", "保存できませんでした", "元のファイルは変更していません。\n" + ex.Message, "OK");
            return false;
        }
        finally
        {
            UpdateUi();
        }
    }

    // ================================================================ 印刷

    void Print_Click(object sender, RoutedEventArgs e)
    {
        if (_s == null || _busy) return;
        if (_auto) ExitAuto(apply: false);
        CommitText();
        var w = new PrintWindow(_s, _s.CurrentIndex) { Owner = this };
        w.ShowDialog();
    }

    // ================================================================ ページ表示

    async Task ShowPageAsync(int index)
    {
        if (_s == null) return;
        CommitText();
        var s = _s;
        SetBusy("読み込んでいます…");
        try
        {
            var buf = await Task.Run(() => s.LoadPage(index));
            if (s != _s) return;
            _bmp = null;
            _display = null;
            Overlay.ImageWidth = buf.Width;
            Overlay.ImageHeight = buf.Height;
            _selection = null;
            Overlay.Selection = null;
            if (PageList.SelectedIndex != index) PageList.SelectedIndex = index;
            PageList.ScrollIntoView(PageList.SelectedItem);
        }
        catch (Exception ex)
        {
            Log.Error("ページの読み込みエラー", ex);
            MessageDialog.Show(this, "表示", "ページを読み込めませんでした", ex.Message, "OK");
        }
        finally
        {
            SetBusy(null);
            ApplyZoom();
            UpdateUi();
            if (_auto) UpdateAutoView();
        }
    }

    async void PageList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_s == null || PageList.SelectedIndex < 0 || PageList.SelectedIndex == _s.CurrentIndex) return;
        if (_busy) { PageList.SelectedIndex = _s.CurrentIndex; return; }
        await ShowPageAsync(PageList.SelectedIndex);
    }

    async Task GoPageAsync(int delta)
    {
        if (_s == null || _busy) return;
        int i = Math.Clamp(_s.CurrentIndex + delta, 0, _s.File.Pages.Count - 1);
        if (i == _s.CurrentIndex) return;
        if (_auto && !ScopeAll.IsChecked == true) return;
        await ShowPageAsync(i);
    }

    async void PrevPage_Click(object sender, RoutedEventArgs e) => await GoPageAsync(-1);
    async void NextPage_Click(object sender, RoutedEventArgs e) => await GoPageAsync(1);

    void StartThumbnails()
    {
        _thumbCts?.Cancel();
        if (_s == null) return;
        var cts = _thumbCts = new CancellationTokenSource();
        var s = _s;
        _ = Task.Run(async () =>
        {
            for (int i = 0; i < s.File.Pages.Count && !cts.IsCancellationRequested; i++)
            {
                try
                {
                    var p = s.File.Pages[i];
                    PageBuffer buf = i == s.CurrentIndex && s.Current != null ? s.Current : s.File.Decode(i, cts.Token);
                    var th = Imaging.Downscale(buf, p.XDpi, p.YDpi, 152, 212);
                    int idx = i;
                    await Dispatcher.InvokeAsync(() => { if (s == _s && idx < _pages.Count && _pages[idx].Thumb == null) _pages[idx].Thumb = th; });
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { Log.Warn("縮小表示を作れない: " + ex.Message); }
            }
        });
    }

    async Task RefreshThumbAsync(int index)
    {
        if (_s == null || index >= _pages.Count) return;
        var s = _s;
        var p = s.InfoOf(index);
        try
        {
            var th = await Task.Run(() => Imaging.Downscale(index == s.CurrentIndex ? s.Current! : s.PageForSave(index), p.XDpi, p.YDpi, 152, 212));
            if (s == _s) _pages[index].Thumb = th;
        }
        catch (Exception ex) { Log.Warn("縮小表示の更新に失敗: " + ex.Message); }
    }

    // ================================================================ 拡大・縮小

    void ApplyZoom()
    {
        if (_s?.Current == null) return;
        var p = _s.CurrentInfo;
        double baseW = p.Width / p.XDpi * 96, baseH = p.Height / p.YDpi * 96;   // 原寸（100%）の大きさ
        if (_fit)
        {
            double vw = Math.Max(100, Scroller.ActualWidth - 48), vh = Math.Max(100, Scroller.ActualHeight - 48);
            _zoom = Math.Min(vw / baseW, vh / baseH);
        }
        PageSurface.Width = Math.Max(1, baseW * _zoom);
        PageSurface.Height = Math.Max(1, baseH * _zoom);
        ZoomText.Text = $"{Math.Round(_zoom * 100):0}%";
        // 縮小時はなめらかに、拡大時は画素をくっきり
        // 画面の画素より細かいときは自前で縮小する（細い線や小さな点が消えないように）
        double dpiScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int tw = (int)Math.Round(PageSurface.Width * dpiScale), th = (int)Math.Round(PageSurface.Height * dpiScale);
        var buf = _s.Current;
        if (tw < buf.Width * 0.9 && tw > 0 && th > 0)
        {
            if (_display == null || _display.PixelWidth != tw || _display.PixelHeight != th)
            {
                _display = new WriteableBitmap(tw, th, 96, 96, Imaging.FormatOf(buf), null);
                Imaging.RenderReduced(buf, _display, 0, 0, tw, th);
            }
            _bmp = null;   // 原寸の画像は拡大したときだけ作る（メモリを抑える）
            PageImage.Source = _display;
            RenderOptions.SetBitmapScalingMode(PageImage, BitmapScalingMode.Linear);
        }
        else
        {
            _display = null;
            _bmp ??= Imaging.ToWriteable(buf);
            PageImage.Source = _bmp;
            RenderOptions.SetBitmapScalingMode(PageImage, BitmapScalingMode.NearestNeighbor);
        }
        Overlay.InvalidateVisual();
        PositionText();
    }

    WriteableBitmap? _display;

    /// <summary>画素を変えた範囲を画面に反映する。</summary>
    void UpdateView(PixelRect area)
    {
        var buf = _s?.Current;
        if (buf == null) return;
        var fmt = Imaging.FormatOf(buf);
        bool sized = Overlay.ImageWidth != buf.Width || Overlay.ImageHeight != buf.Height;
        if (sized || (_bmp != null && (_bmp.Format != fmt || _bmp.PixelWidth != buf.Width)) || (_display != null && _display.Format != fmt))
        {
            // 白黒⇔カラー・縦横が変わった（回転・元に戻す・やり直し）
            Overlay.ImageWidth = buf.Width;
            Overlay.ImageHeight = buf.Height;
            if (sized) { _selection = null; Overlay.Selection = null; }
            _bmp = null;
            _display = null;
            ApplyZoom();
            return;
        }
        if (_bmp != null) Imaging.Update(_bmp, buf, area);
        if (_display != null)
        {
            double fx = (double)buf.Width / _display.PixelWidth, fy = (double)buf.Height / _display.PixelHeight;
            Imaging.RenderReduced(buf, _display, (int)Math.Floor(area.X / fx) - 1, (int)Math.Floor(area.Y / fy) - 1,
                (int)Math.Ceiling(area.Right / fx) + 1, (int)Math.Ceiling(area.Bottom / fy) + 1);
        }
    }
    void SetZoom(double z, Point? anchorInSurface = null)
    {
        if (_s?.Current == null) return;
        z = Math.Clamp(z, 0.05, 8);
        Point anchorView = anchorInSurface != null ? PageSurface.TranslatePoint(anchorInSurface.Value, Scroller) : new Point(Scroller.ViewportWidth / 2, Scroller.ViewportHeight / 2);
        Point rel = anchorInSurface ?? Scroller.TranslatePoint(anchorView, PageSurface);
        double fx = rel.X / Math.Max(1, PageSurface.ActualWidth), fy = rel.Y / Math.Max(1, PageSurface.ActualHeight);
        _fit = false;
        _zoom = z;
        ApplyZoom();
        Scroller.UpdateLayout();
        // 拡大の中心がずれないように、スクロール位置を合わせる
        var newPt = PageSurface.TranslatePoint(new Point(fx * PageSurface.ActualWidth, fy * PageSurface.ActualHeight), Scroller);
        Scroller.ScrollToHorizontalOffset(Scroller.HorizontalOffset + newPt.X - anchorView.X);
        Scroller.ScrollToVerticalOffset(Scroller.VerticalOffset + newPt.Y - anchorView.Y);
    }

    void ZoomStep(int dir, Point? anchor = null)
    {
        double z = dir > 0 ? ZoomSteps.FirstOrDefault(v => v > _zoom * 1.01, ZoomSteps[^1])
                           : ZoomSteps.LastOrDefault(v => v < _zoom * 0.99, ZoomSteps[0]);
        SetZoom(z, anchor);
    }

    void ZoomIn_Click(object sender, RoutedEventArgs e) => ZoomStep(1);
    void ZoomOut_Click(object sender, RoutedEventArgs e) => ZoomStep(-1);
    void Fit_Click(object sender, RoutedEventArgs e) { _fit = true; ApplyZoom(); }

    void Scroller_SizeChanged(object sender, SizeChangedEventArgs e) { if (_fit) ApplyZoom(); }

    void Scroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            ZoomStep(e.Delta > 0 ? 1 : -1, e.GetPosition(PageSurface));
            e.Handled = true;
        }
        else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            Scroller.ScrollToHorizontalOffset(Scroller.HorizontalOffset - e.Delta);
            e.Handled = true;
        }
    }

    // ================================================================ 道具

    void Tool_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        CommitText();
        var t = sender == ToolEraser ? Tool.Eraser : sender == ToolAuto ? Tool.Auto : sender == ToolText ? Tool.Text
              : sender == ToolRect ? Tool.Rect : sender == ToolPen ? Tool.Pen : Tool.Range;
        if (t == Tool.Auto)
        {
            if (_s == null || !_s.Editable) { RestoreToolRadio(); return; }
            _toolBeforeAuto = _tool;
            _tool = Tool.Auto;
            EnterAuto();
            return;
        }
        _tool = t;
        _selection = null;
        if (Overlay != null) { Overlay.Selection = null; Overlay.CursorAt = null; Overlay.InvalidateVisual(); }
        UpdateUi();
    }

    void RestoreToolRadio()
    {
        _tool = _toolBeforeAuto;
        RadioOf(_tool).IsChecked = true;
    }

    RadioButton RadioOf(Tool t) => t switch
    {
        Tool.Eraser => ToolEraser,
        Tool.Text => ToolText,
        Tool.Rect => ToolRect,
        Tool.Pen => ToolPen,
        _ => ToolRange,
    };

    void EraserSize_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (EraserSizeText != null) EraserSizeText.Text = $"{EraserSize.Value:0} mm";
    }

    void RangeMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        Overlay.SelectionOutside = RangeOutside.IsChecked == true;
        Overlay.InvalidateVisual();
    }

    (double rx, double ry) EraserRadius()
    {
        var p = _s!.CurrentInfo;
        double mm = EraserSize.Value / 2;
        return (mm / 25.4 * p.XDpi, mm / 25.4 * p.YDpi);
    }

    PixelRect SelectionFrom(Point a, Point b)
    {
        var buf = _s!.Current!;
        int l = (int)Math.Floor(Math.Min(a.X, b.X)), t = (int)Math.Floor(Math.Min(a.Y, b.Y));
        int r = (int)Math.Ceiling(Math.Max(a.X, b.X)), btm = (int)Math.Ceiling(Math.Max(a.Y, b.Y));
        return PixelRect.FromLTRB(l, t, r, btm).Intersect(buf.Bounds);
    }

    bool CanEdit => _s?.Current != null && _s.Editable && !_busy;

    void Surface_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!CanEdit) return;
        var px = Overlay.ToPixel(e.GetPosition(PageSurface));
        if (_auto)
        {
            if (ScopeRect.IsChecked == true)
            {
                BeginDrag(px);
            }
            else
            {
                int hit = Overlay.HitMarker(e.GetPosition(PageSurface));
                if (hit >= 0) ToggleMarker(hit);
            }
            return;
        }
        if (_tool == Tool.Eraser)
        {
            _eraseRec = _s!.History.Begin("消しゴム");
            _eraseArea = default;
            _lastErasePx = px;
            BeginDrag(px);
            EraseAt(px, px);
        }
        else if (_tool == Tool.Range)
        {
            BeginDrag(px);
        }
        else if (_tool == Tool.Pen)
        {
            _stroke = new List<Point> { px };
            SetInkPreview();
            Overlay.Stroke = _stroke;
            Overlay.InvalidateVisual();
            BeginDrag(px);
        }
        else if (_tool == Tool.Rect)
        {
            SetInkPreview();
            Overlay.Shape = (px, px);
            Overlay.ShapeFill = RectFill.IsChecked == true;
            BeginDrag(px);
        }
        else if (_tool == Tool.Text)
        {
            // 入力中なら、外をクリックしたので確定する
            if (_textBox != null) { CommitText(); return; }
            e.Handled = true;
            if (HitText(px, out var entry, out var item))
            {
                // 書いた文字をつかむ：取り除いて入力欄に戻し、そのままドラッグで動かせる
                if (!LiftText(entry!, item!)) return;
                _movingText = true;
                _moveStartPx = px;
                _moveStartOrigin = _textOrigin;
                PageSurface.CaptureMouse();
                return;
            }
            BeginText(px, "");
        }
    }

    void SetInkPreview()
    {
        var p = _s!.CurrentInfo;
        Overlay.InkColor = _inkColor[_tool];
        Overlay.InkWidthPx = Ink.MmToPx(p, _inkWidth.GetValueOrDefault(_tool, 1));
    }

    void BeginDrag(Point px)
    {
        _dragging = true;
        _dragStartPx = px;
        PageSurface.CaptureMouse();
    }

    void Surface_MouseMove(object sender, MouseEventArgs e)
    {
        if (_s?.Current == null) return;
        var pos = e.GetPosition(PageSurface);
        var px = Overlay.ToPixel(pos);
        if (_tool == Tool.Eraser && !_auto && CanEdit)
        {
            var (rx, ry) = EraserRadius();
            Overlay.CursorAt = px;
            Overlay.CursorRx = rx;
            Overlay.CursorRy = ry;
            Overlay.CursorSquare = ShapeSquare.IsChecked == true;
            if (_dragging && _eraseRec != null)
            {
                EraseAt(_lastErasePx, px);
                _lastErasePx = px;
            }
            Overlay.InvalidateVisual();
        }
        else if (_movingText)
        {
            MoveTextTo(px);
        }
        else if (_tool == Tool.Text && !_auto && _textBox == null && CanEdit)
        {
            PageSurface.Cursor = HitText(px, out _, out _) ? Cursors.SizeAll : Cursors.IBeam;
        }
        else if (_dragging && _tool == Tool.Pen && _stroke != null && !_auto)
        {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                _stroke = new List<Point> { _stroke[0], px };   // Shift で直線
            else
            {
                var last = _stroke[^1];
                double dx = (px.X - last.X) * Overlay.Sx, dy = (px.Y - last.Y) * Overlay.Sy;
                if (dx * dx + dy * dy >= 1) _stroke.Add(px);
            }
            Overlay.Stroke = _stroke;
            Overlay.InvalidateVisual();
        }
        else if (_dragging && _tool == Tool.Rect && Overlay.Shape is { } sh && !_auto)
        {
            Overlay.Shape = (sh.a, px);
            Overlay.InvalidateVisual();
        }
        else if (_dragging && (_tool == Tool.Range || _auto))
        {
            _selection = SelectionFrom(_dragStartPx, px);
            Overlay.Selection = _selection;
            Overlay.InvalidateVisual();
        }
        else if (_auto)
        {
            PageSurface.Cursor = Overlay.HitMarker(pos) >= 0 ? Cursors.Hand : null;
        }
    }

    void Surface_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_movingText) { EndMoveText(); PageSurface.ReleaseMouseCapture(); return; }
        if (!_dragging) return;
        _dragging = false;
        PageSurface.ReleaseMouseCapture();
        FinishDrag();
    }

    void Surface_LostCapture(object sender, MouseEventArgs e)
    {
        if (_movingText) EndMoveText();
        if (_dragging) { _dragging = false; FinishDrag(); }
    }

    void FinishDrag()
    {
        if (_eraseRec != null)
        {
            _s!.History.Commit(_eraseRec);
            if (_eraseRec.HasChanges) AfterCurrentEdited();
            _eraseRec = null;
            return;
        }
        if (_stroke != null)
        {
            var pts = _stroke;
            _stroke = null;
            Overlay.Stroke = null;
            Overlay.InvalidateVisual();
            var (bounds, draw) = Ink.Stroke(_s!.CurrentInfo, pts, _inkWidth[Tool.Pen]);
            ApplyDraw("ペン", _inkColor[Tool.Pen], (bounds, draw, true));
            return;
        }
        if (Overlay.Shape is { } sh)
        {
            Overlay.Shape = null;
            Overlay.InvalidateVisual();
            double w = Math.Abs(sh.b.X - sh.a.X) * Overlay.Sx, h = Math.Abs(sh.b.Y - sh.a.Y) * Overlay.Sy;
            if (w < 3 && h < 3) return;   // クリックしただけ
            var p = _s!.CurrentInfo;
            var parts = new List<(Rect, Action<DrawingContext>, bool)>();
            if (RectFill.IsChecked == true)
            {
                var (fb, fd) = Ink.RectShape(p, sh.a, sh.b, 0, fillOnly: true);
                parts.Add((fb, fd, true));
            }
            var (ob, od) = Ink.RectShape(p, sh.a, sh.b, _inkWidth[Tool.Rect], fillOnly: false);
            parts.Add((ob, od, false));
            ApplyDraw("四角", _inkColor[Tool.Rect], parts.ToArray());
            return;
        }
        if (_selection is { } sel && (sel.Width < 3 || sel.Height < 3)) { _selection = null; Overlay.Selection = null; Overlay.InvalidateVisual(); }
        if (_auto) { if (ScopeRect.IsChecked == true) StartDetect(); return; }
        UpdateUi();
    }

    void Surface_MouseLeave(object sender, MouseEventArgs e)
    {
        if (Overlay.CursorAt != null) { Overlay.CursorAt = null; Overlay.InvalidateVisual(); }
    }

    /// <summary>a から b まで、消しゴムの形を少しずつずらしながら白にする。</summary>
    void EraseAt(Point a, Point b)
    {
        var s = _s!;
        var buf = s.Current!;
        var (rx, ry) = EraserRadius();
        bool square = ShapeSquare.IsChecked == true;
        double dx = b.X - a.X, dy = b.Y - a.Y;
        int steps = Math.Max(1, (int)Math.Ceiling(Math.Max(Math.Abs(dx) / rx, Math.Abs(dy) / ry) * 3));
        var area = default(PixelRect);
        for (int i = 0; i <= steps; i++)
        {
            double cx = a.X + dx * i / steps, cy = a.Y + dy * i / steps;
            var box = PixelRect.FromLTRB((int)Math.Floor(cx - rx), (int)Math.Floor(cy - ry), (int)Math.Ceiling(cx + rx) + 1, (int)Math.Ceiling(cy + ry) + 1).Intersect(buf.Bounds);
            if (box.IsEmpty) continue;
            _eraseRec!.Touch(s.CurrentIndex, buf, box);
            if (square) buf.FillWhite(box);
            else buf.FillWhiteEllipse(cx, cy, rx, ry);
            area = area.Union(box);
        }
        if (!area.IsEmpty)
        {
            UpdateView(area);
            _eraseArea = _eraseArea.Union(area);
        }
    }

    void RangeApply_Click(object sender, RoutedEventArgs e) => ApplyRange();

    void ApplyRange()
    {
        if (!CanEdit || _selection is not { IsEmpty: false } sel || _tool != Tool.Range || _auto) return;
        var s = _s!;
        var buf = s.Current!;
        var rec = s.History.Begin("範囲削除");
        var rects = new List<PixelRect>();
        if (RangeInside.IsChecked == true) rects.Add(sel);
        else
        {
            int w = buf.Width, h = buf.Height;
            rects.Add(new PixelRect(0, 0, w, sel.Y));
            rects.Add(PixelRect.FromLTRB(0, sel.Bottom, w, h));
            rects.Add(PixelRect.FromLTRB(0, sel.Y, sel.X, sel.Bottom));
            rects.Add(PixelRect.FromLTRB(sel.Right, sel.Y, w, sel.Bottom));
        }
        var area = default(PixelRect);
        foreach (var r in rects.Where(r => !r.IsEmpty))
        {
            rec.Touch(s.CurrentIndex, buf, r);
            buf.FillWhite(r);
            area = area.Union(r);
        }
        s.History.Commit(rec);
        UpdateView(area);
        _selection = null;
        Overlay.Selection = null;
        Overlay.InvalidateVisual();
        AfterCurrentEdited();
    }

    void AfterCurrentEdited()
    {
        _s!.MarkCurrentChanged();
        _pages[_s.CurrentIndex].Changed = true;
        UpdateUi();
        _ = RefreshThumbAsync(_s.CurrentIndex);
    }

    // ================================================================ 書き込む道具（ペン・四角・文字）

    /// <summary>
    /// 形を画素に描き込む（1回の「元に戻す」で戻る）。白黒・グレーのページに色を描くときは、先にカラーにする。
    /// multiply=true は半透明（下の文字が見えたまま）。
    /// </summary>
    UndoManager.Entry? ApplyDraw(string label, Color c, params (Rect bounds, Action<DrawingContext> draw, bool multiply)[] parts)
        => ApplyDraw(label, c, null, parts);

    /// <summary>before は描く前に行う画素の変更（直す前の文字を取り除くなど）。変えた範囲を返す。</summary>
    UndoManager.Entry? ApplyDraw(string label, Color c, Func<UndoManager.Recorder, PageBuffer, PixelRect>? before,
                                 params (Rect bounds, Action<DrawingContext> draw, bool multiply)[] parts)
    {
        if (!CanEdit || (before == null && parts.All(x => x.bounds.IsEmpty))) return null;
        var s = _s!;
        var rec = s.History.Begin(label);
        bool converted = false;
        try
        {
            if (parts.Any(x => !x.bounds.IsEmpty) && PageBuffer.NeedsColor(s.Current!.Kind, c.R, c.G, c.B))
            {
                var from = s.CurrentInfo.ColorLabel;
                s.ConvertCurrentToRgb(rec);
                converted = true;
                Log.Info($"{label}: {s.CurrentIndex + 1}ページ目を {from}→カラー");
            }
            var buf = s.Current!;
            var area = before?.Invoke(rec, buf) ?? default;
            foreach (var (bounds, draw, multiply) in parts)
                if (!bounds.IsEmpty) area = area.Union(Ink.Paint(buf, s.CurrentIndex, rec, bounds, draw, c, multiply));
            s.History.Commit(rec);
            if (converted) { _bmp = null; _display = null; ApplyZoom(); }
            else if (!area.IsEmpty) UpdateView(area);
        }
        catch (Exception ex)
        {
            s.History.Commit(rec);
            Log.Error(label + "でエラー", ex);
            _bmp = null; _display = null; ApplyZoom();
            MessageDialog.Show(this, label, "描き込めませんでした", "「元に戻す」で、描く前に戻せます。\n" + ex.Message, "OK");
        }
        if (rec.HasChanges) AfterCurrentEdited();
        return rec.HasChanges ? rec.Entry : null;
    }

    void BeginText(Point px, string text)
    {
        var tb = new TextBox
        {
            Style = (Style)FindResource("InlineTextBox"),
            MinWidth = 24,
            FontFamily = Ink.DocFont,
            Text = text,
            ToolTip = "入力欄の外をクリックするか Ctrl+Enter で確定、Esc で取り消し",
        };
        _textBox = tb;
        _textOrigin = px;
        TextLayer.Children.Add(tb);

        // 入力欄の左上の「移動」つまみ：ドラッグで文字を動かす
        var grip = new Border
        {
            Background = (Brush)FindResource("Accent"),
            CornerRadius = new CornerRadius(4, 4, 0, 0),
            Padding = new Thickness(6, 1, 7, 2),
            Cursor = Cursors.SizeAll,
            ToolTip = "ドラッグして文字を動かします",
            Child = new TextBlock { Text = "✥ 移動", Foreground = Brushes.White, FontSize = 11.5 },
        };
        grip.MouseLeftButtonDown += (_, e) =>
        {
            _movingText = true;
            _moveStartPx = Overlay.ToPixel(e.GetPosition(PageSurface));
            _moveStartOrigin = _textOrigin;
            grip.CaptureMouse();
            e.Handled = true;
        };
        grip.MouseMove += (_, e) => { if (_movingText) MoveTextTo(Overlay.ToPixel(e.GetPosition(PageSurface))); };
        grip.MouseLeftButtonUp += (_, e) => { if (_movingText) { EndMoveText(); grip.ReleaseMouseCapture(); e.Handled = true; } };
        grip.LostMouseCapture += (_, _) => { if (_movingText) EndMoveText(); };
        _textGrip = grip;
        TextLayer.Children.Add(grip);

        PositionText();
        Dispatcher.BeginInvoke(() => { tb.Focus(); Keyboard.Focus(tb); tb.CaretIndex = tb.Text.Length; }, System.Windows.Threading.DispatcherPriority.Input);
        UpdateUi();
    }

    void MoveTextTo(Point px)
    {
        if (_textBox == null || _s?.Current == null) return;
        var o = new Point(_moveStartOrigin.X + px.X - _moveStartPx.X, _moveStartOrigin.Y + px.Y - _moveStartPx.Y);
        // ページの外に出してしまわないよう、左上はページの中に
        var b = _s.Current.Bounds;
        _textOrigin = new Point(Math.Clamp(o.X, 0, b.Width - 1), Math.Clamp(o.Y, 0, b.Height - 1));
        PositionText();
    }

    void EndMoveText()
    {
        _movingText = false;
        if (_textBox is { } tb) Dispatcher.BeginInvoke(() => { tb.Focus(); Keyboard.Focus(tb); }, System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>入力欄を、仕上がりと同じ位置・大きさ・色・行間にする。</summary>
    void PositionText()
    {
        if (_textBox == null || _s?.Current == null) return;
        var p = _s.CurrentInfo;
        double sx = PageSurface.Width / p.Width, sy = PageSurface.Height / p.Height;
        if (double.IsNaN(sx) || double.IsNaN(sy)) return;
        bool bold = TextBold.IsChecked == true;
        _textBox.FontSize = Math.Max(1, Ink.PtToPx(p, TextSize.Value) * sy);
        _textBox.FontWeight = bold ? FontWeights.Bold : FontWeights.Normal;
        double ls = TextLineSpacing.Value;
        if (Math.Abs(ls - 1) > 0.001)
        {
            TextBlock.SetLineStackingStrategy(_textBox, LineStackingStrategy.BlockLineHeight);
            TextBlock.SetLineHeight(_textBox, Math.Max(1, Ink.NormalLineHeightPx(p, TextSize.Value, bold) * ls * sy));
        }
        else
        {
            _textBox.ClearValue(TextBlock.LineStackingStrategyProperty);
            _textBox.ClearValue(TextBlock.LineHeightProperty);
        }
        var c = _inkColor[Tool.Text];
        _textBox.Foreground = new SolidColorBrush(c);
        _textBox.CaretBrush = new SolidColorBrush(c);
        // 入力欄の中の、1文字目の位置（行の左上）を仕上がりの位置に合わせる
        _textBox.UpdateLayout();
        var first = _textBox.GetRectFromCharacterIndex(0);
        double ox = first.IsEmpty || double.IsInfinity(first.X) ? 2 : first.X;
        double oy = first.IsEmpty || double.IsInfinity(first.Y) ? 0 : first.Y;
        double left = _textOrigin.X * sx - ox, top = _textOrigin.Y * sy - oy;
        Canvas.SetLeft(_textBox, left);
        Canvas.SetTop(_textBox, top);
        if (_textGrip != null)
        {
            _textGrip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(_textGrip, left - 3);
            double gh = _textGrip.DesiredSize.Height;
            // ページの上端では隠れるので、入力欄の下に出す
            Canvas.SetTop(_textGrip, top - 3 - gh >= 0 ? top - 3 - gh : top + _textBox.ActualHeight + 3);
        }
    }

    /// <summary>今のページで、px の位置にある、直せる文字（新しいものが優先）。</summary>
    bool HitText(Point px, out UndoManager.Entry? entry, out TextItem? item)
    {
        entry = null; item = null;
        if (_s?.Current == null) return false;
        var p = _s.CurrentInfo;
        double pad = Ink.MmToPx(p, 1);
        int best = -1;
        foreach (var (e, t) in _textItems)
        {
            if (t.Page != _s.CurrentIndex) continue;
            var r = t.Bounds;
            r.Inflate(pad * Ink.XScale(p), pad);
            if (!r.Contains(px)) continue;
            int i = _s.History.IndexOf(e);
            if (i <= best || _s.History.TurnedAfter(e, t.Page)) continue;
            // 直したあとの文字があれば、古い方はもう無い
            if (_textReplaces.Any(kv => kv.Value == e && _s.History.IsApplied(kv.Key))) continue;
            best = i; entry = e; item = t;
        }
        return entry != null;
    }

    /// <summary>書いた文字を画像から取り除いて、入力欄に戻す。できなければ false。</summary>
    bool LiftText(UndoManager.Entry entry, TextItem item)
    {
        var s = _s!;
        if (s.History.ChangedAfter(entry, item.Page))
        {
            FlashStatus("この文字の上に後から書き込み・消去をしたため、直せません（元に戻すと直せます）");
            return false;
        }
        var rec = s.History.Begin("文字の編集");
        var area = s.History.RestoreBefore(entry, item.Page, s.Current!, rec);
        UpdateView(area);
        _liftEntry = entry;
        _liftRec = rec;
        // 設定をその文字に合わせる
        _syncing = true;
        try
        {
            TextSize.Value = item.SizePt;
            TextLineSpacing.Value = item.LineSpacing;
            TextBold.IsChecked = item.Bold;
            _inkColor[Tool.Text] = item.Color;
        }
        finally { _syncing = false; }
        TextSize_ValueChanged(this, null!);
        TextLineSpacing_ValueChanged(this, null!);
        UpdateDrawPanel();
        BeginText(item.Origin, item.Text);
        return true;
    }

    /// <summary>取り除いていた文字を画像に戻す（直すのをやめたとき・確定の直前）。</summary>
    void UnliftText()
    {
        if (_liftRec == null) return;
        var area = _liftRec.Revert(_s!.CurrentIndex, _s.Current!);
        _liftRec = null;
        UpdateView(area);
    }

    /// <summary>入力中の文字を画像に描き込む。書いた文字を直していたときは、元の文字と入れ替える。</summary>
    void CommitText()
    {
        if (_textBox == null) return;
        var text = _textBox.Text.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd();
        var liftEntry = _liftEntry;
        var old = liftEntry != null ? _textItems.GetValueOrDefault(liftEntry) : null;
        var origin = _textOrigin;
        CancelText();   // 取り除いていた文字は、いったん元に戻る
        if (!CanEdit) return;
        if (old == null && string.IsNullOrWhiteSpace(text)) return;
        var p = _s!.CurrentInfo;
        double size = TextSize.Value, ls = TextLineSpacing.Value;
        bool bold = TextBold.IsChecked == true;
        var color = _inkColor[Tool.Text];
        if (old != null && old.Text == text && old.Origin == origin && old.SizePt == size && old.Bold == bold && old.Color == color && Math.Abs(old.LineSpacing - ls) < 0.001)
            return;   // 何も変えていない

        var (bounds, draw) = string.IsNullOrWhiteSpace(text) ? (Rect.Empty, (Action<DrawingContext>)(_ => { })) : Ink.Text(p, text, origin, size, bold, ls);
        string label = old == null ? "文字入れ"
                     : bounds.IsEmpty ? "文字の削除"
                     : old.Text == text && old.SizePt == size && old.Bold == bold && old.Color == color && Math.Abs(old.LineSpacing - ls) < 0.001 ? "文字の移動"
                     : "文字の編集";
        int page = _s.CurrentIndex;
        var hist = _s.History;
        Func<UndoManager.Recorder, PageBuffer, PixelRect>? before = liftEntry == null ? null
            : (rec, buf) => hist.ChangedAfter(liftEntry, page) ? default : hist.RestoreBefore(liftEntry, page, buf, rec);
        var entry = ApplyDraw(label, color, before, (bounds, draw, false));
        if (entry == null) return;
        if (!bounds.IsEmpty) _textItems[entry] = new TextItem(page, text, origin, size, bold, color, ls, bounds);
        if (liftEntry != null) _textReplaces[entry] = liftEntry;
    }

    void CancelText()
    {
        if (_textBox == null) return;
        _movingText = false;
        _textBox = null;
        _textGrip = null;
        TextLayer.Children.Clear();
        if (_s?.Current != null) UnliftText();
        _liftRec = null;
        _liftEntry = null;
        UpdateUi();
    }

    static readonly int[] PaletteHues = { 0, 25, 48, 95, 150, 195, 225, 270, 320 };

    /// <summary>「その他の色」の一覧を作る。</summary>
    void BuildPalette()
    {
        var colors = new List<Color>();
        foreach (double l in new[] { 0.85, 0.7, 0.55, 0.42, 0.3 })
            foreach (int h in PaletteHues.Take(8))
                colors.Add(FromHsl(h, 0.85, l));
        foreach (int g in new[] { 0, 0x33, 0x55, 0x77, 0x99, 0xBB, 0xDD, 0xFF })
            colors.Add(Color.FromRgb((byte)g, (byte)g, (byte)g));
        foreach (var c in colors)
        {
            var b = new Button { Style = (Style)FindResource("PaletteCell"), Background = new SolidColorBrush(c), Tag = c, ToolTip = $"#{c.R:X2}{c.G:X2}{c.B:X2}" };
            b.Click += (_, _) =>
            {
                _customColor = (Color)b.Tag;
                PalettePopup.IsOpen = false;
                SetInkColor(_customColor.Value);
            };
            PaletteGrid.Children.Add(b);
        }
    }

    static Color FromHsl(double h, double s, double l)
    {
        double c = (1 - Math.Abs(2 * l - 1)) * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = l - c / 2;
        (double r, double g, double b) = h < 60 ? (c, x, 0.0) : h < 120 ? (x, c, 0.0) : h < 180 ? (0.0, c, x)
                                       : h < 240 ? (0.0, x, c) : h < 300 ? (x, 0.0, c) : (c, 0.0, x);
        return Color.FromRgb((byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
    }

    void Color_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncing || !IsLoaded) return;
        if (sender is RadioButton { Tag: string hex }) SetInkColor((Color)ColorConverter.ConvertFromString(hex));
    }

    void ColorCustom_Click(object sender, RoutedEventArgs e) => PalettePopup.IsOpen = true;

    void PalettePopup_Closed(object? sender, EventArgs e) => SyncColorSwatches();

    void SetInkColor(Color c)
    {
        if (IsDrawTool(_tool)) _inkColor[_tool] = c;
        UpdateDrawPanel();
        PositionText();
        _textBox?.Focus();
    }

    /// <summary>今の道具の色に合わせて、色の丸の選択を合わせる。</summary>
    void SyncColorSwatches()
    {
        if (!IsDrawTool(_tool)) return;
        var c = _inkColor[_tool];
        _syncing = true;
        try
        {
            bool found = false;
            foreach (var rb in ColorGrid.Children.OfType<RadioButton>())
            {
                if (rb.Tag is string hex && (Color)ColorConverter.ConvertFromString(hex) == c) { rb.IsChecked = true; found = true; }
            }
            var custom = found ? _customColor : c;
            ColorCustom.Background = custom is { } cc ? new SolidColorBrush(cc) : Brushes.White;
            ColorCustomPlus.Foreground = custom is { } c2 && (c2.R * 299 + c2.G * 587 + c2.B * 114) / 1000 < 140 ? Brushes.White : (Brush)FindResource("Text");
            if (!found) { _customColor = c; ColorCustom.IsChecked = true; }
        }
        finally { _syncing = false; }
    }

    void UpdateDrawPanel()
    {
        bool draw = IsDrawTool(_tool) && !_auto;
        DrawPanel.Visibility = draw ? Visibility.Visible : Visibility.Collapsed;
        if (!draw) return;
        DrawTitle.Text = _tool switch { Tool.Pen => "ペンの設定", Tool.Rect => "四角の設定", _ => "文字の設定" };
        WidthRow.Visibility = _tool != Tool.Text ? Visibility.Visible : Visibility.Collapsed;
        TextOptions.Visibility = _tool == Tool.Text ? Visibility.Visible : Visibility.Collapsed;
        RectFill.Visibility = _tool == Tool.Rect ? Visibility.Visible : Visibility.Collapsed;
        if (_tool != Tool.Text)
        {
            _syncing = true;
            DrawWidth.Value = _inkWidth[_tool];
            _syncing = false;
            DrawWidthText.Text = $"{DrawWidth.Value:0.#} mm";
        }
        DrawHint.Text = _tool switch
        {
            Tool.Pen => "線は半透明です。下の文字は見えたままです。Shift キーを押しながらドラッグすると直線になります。",
            Tool.Rect => "ページ上をドラッグして四角を描きます。" + (RectFill.IsChecked == true ? "中は半透明で塗ります。" : ""),
            _ => _textBox != null
                ? "入力欄の外をクリックするか Ctrl+Enter で確定します。Esc で取り消します。左上の「移動」をドラッグすると動かせます。"
                : "文字を入れたい所をクリックして入力します。Enter で改行できます。書いた文字はクリックで直せて、ドラッグで動かせます（保存するまで）。",
        };
        SyncColorSwatches();

        var c = _inkColor[_tool];
        var kind = _s?.Current?.Kind;
        bool note = kind != null && PageBuffer.NeedsColor(kind.Value, c.R, c.G, c.B);
        ColorNote.Visibility = note ? Visibility.Visible : Visibility.Collapsed;
        if (note)
            ColorNoteText.Text = kind == PixelKind.Bilevel
                ? "白黒のページに色をつけると、カラーで保存されます（ファイルが大きくなります）。黒なら白黒のままです。"
                : "グレーのページに色をつけると、カラーで保存されます（ファイルが大きくなります）。";
    }

    void DrawWidth_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (DrawWidthText != null) DrawWidthText.Text = $"{DrawWidth.Value:0.#} mm";
        if (_syncing || !IsDrawTool(_tool) || _tool == Tool.Text) return;
        _inkWidth[_tool] = DrawWidth.Value;
    }

    void TextSize_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TextSizeText != null) TextSizeText.Text = $"{TextSize.Value:0} pt";
        PositionText();
    }

    void TextLineSpacing_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TextLineSpacingText != null) TextLineSpacingText.Text = $"{TextLineSpacing.Value:0.0} 倍";
        PositionText();
    }

    void TextStyle_Changed(object sender, RoutedEventArgs e) => PositionText();

    void RectFill_Changed(object sender, RoutedEventArgs e) { if (IsLoaded) UpdateDrawPanel(); }

    // ================================================================ 回転

    void RotateLeft_Click(object sender, RoutedEventArgs e) => _ = RotateAsync(-1, false);
    void RotateRight_Click(object sender, RoutedEventArgs e) => _ = RotateAsync(1, false);
    void RotatePage180_Click(object sender, RoutedEventArgs e) => _ = RotateAsync(2, false);
    void RotateAllRight_Click(object sender, RoutedEventArgs e) => _ = RotateAsync(1, true);
    void RotateAllLeft_Click(object sender, RoutedEventArgs e) => _ = RotateAsync(-1, true);
    void RotateAll180_Click(object sender, RoutedEventArgs e) => _ = RotateAsync(2, true);

    void RotateMore_Click(object sender, RoutedEventArgs e)
    {
        RotateMenu.PlacementTarget = RotateMoreButton;
        RotateMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        RotateMenu.IsOpen = true;
    }

    /// <summary>ページを右回りに 90°×turns 回す（負なら左回り）。画素そのものを回す（1回の「元に戻す」で戻る）。</summary>
    async Task RotateAsync(int turns, bool all)
    {
        if (!CanEdit || _auto || _dragging) return;
        CommitText();
        var s = _s!;
        var pages = all ? Enumerable.Range(0, s.File.Pages.Count).ToList() : new List<int> { s.CurrentIndex };
        string label = (turns == 2 ? "180°回転" : turns > 0 ? "右に回転" : "左に回転") + (all ? "（すべてのページ）" : "");
        var rec = s.History.Begin(label);
        int n = pages.Count;
        SetBusy("回しています…", 0, n);
        try
        {
            await Task.Run(() => s.Rotate(pages, turns, rec,
                done => Dispatcher.BeginInvoke(() => { if (n > 1) SetBusy($"回しています… {done} / {n}ページ", done, n); })));
        }
        catch (Exception ex)
        {
            Log.Error("回転でエラー", ex);
            MessageDialog.Show(this, "回転", "回せませんでした", (rec.HasChanges ? "「元に戻す」で、回す前に戻せます。\n" : "") + ex.Message, "OK");
        }
        finally
        {
            s.History.Commit(rec);
            SetBusy(null);
        }
        if (s != _s) return;
        Log.Info($"{label}: {n}ページ");
        foreach (int i in rec.Entry.PageIndexes)
        {
            _found.Remove(i);
            _excluded.Remove(i);
            _pages[i].Changed = true;
            _ = RefreshThumbAsync(i);
        }
        UpdateView(s.Current!.Bounds);
        UpdateUi();
    }

    // ================================================================ 元に戻す／やり直し

    void Undo_Click(object sender, RoutedEventArgs e) => _ = ApplyHistoryAsync(false);
    void Redo_Click(object sender, RoutedEventArgs e) => _ = ApplyHistoryAsync(true);

    async Task ApplyHistoryAsync(bool redo)
    {
        if (_s == null || _busy || _auto || _dragging) return;
        CommitText();
        if (redo ? !_s.History.CanRedo : !_s.History.CanUndo) return;
        var s = _s;
        var entry = redo ? s.History.PeekRedo! : s.History.PeekUndo!;
        var pages = entry.PageIndexes.ToList();
        // 表示していないページだけの変更なら、そのページを表示してから戻す
        if (!pages.Contains(s.CurrentIndex)) await ShowPageAsync(pages[0]);
        SetBusy(redo ? "やり直しています…" : "元に戻しています…");
        try
        {
            var changed = await Task.Run(() => s.ApplyHistory(redo));
            foreach (var (i, r) in changed)
            {
                _pages[i].Changed = true;
                if (i == s.CurrentIndex) UpdateView(r);
                _ = RefreshThumbAsync(i);
            }
        }
        finally
        {
            SetBusy(null);
            UpdateUi();
        }
    }

    // ================================================================ 自動の汚れ取り

    void EnterAuto()
    {
        _auto = true;
        _selection = null;
        Overlay.Selection = null;
        Overlay.CursorAt = null;
        _found.Clear();
        _excluded.Clear();
        ScopePage.IsChecked = true;
        UpdateUi();
        StartDetect();
    }

    void ExitAuto(bool apply)
    {
        if (!_auto) return;
        _autoCts?.Cancel();
        _auto = false;
        _found.Clear();
        _excluded.Clear();
        _selection = null;
        Overlay.Selection = null;
        Overlay.Markers = Array.Empty<PixelRect>();
        Overlay.InvalidateVisual();
        PageSurface.Cursor = null;
        RestoreToolRadio();
        UpdateUi();
    }

    void AutoOption_Changed(object sender, RoutedEventArgs e)
    {
        if (!_auto) return;
        if (sender != ScopeRect && Overlay != null) { _selection = null; Overlay.Selection = null; }
        StartDetect();
    }

    SpeckSize SelectedSize => SizeSmall.IsChecked == true ? SpeckSize.Small : SizeLarge.IsChecked == true ? SpeckSize.Large : SpeckSize.Medium;

    async void StartDetect()
    {
        if (_s?.Current == null) return;
        _autoCts?.Cancel();
        var cts = _autoCts = new CancellationTokenSource();
        var s = _s;
        var size = SelectedSize;
        _found.Clear();
        _excluded.Clear();
        UpdateAutoView();

        if (ScopeRect.IsChecked == true && _selection == null)
        {
            AutoHint.Text = "ページ上をドラッグして、汚れを探す範囲を囲んでください。";
            return;
        }
        AutoHint.Text = "残したい点は、印をクリックすると外せます。";
        bool all = ScopeAll.IsChecked == true;
        var region = ScopeRect.IsChecked == true ? _selection : null;
        var pageList = all ? Enumerable.Range(0, s.File.Pages.Count).ToList() : new List<int> { s.CurrentIndex };
        AutoApply.IsEnabled = false;
        AutoCount.Text = "…";
        try
        {
            if (all) SetBusy("すべてのページを調べています…", 0, pageList.Count);
            int done = 0;
            foreach (int i in pageList)
            {
                var p = s.InfoOf(i);
                var list = await Task.Run(() =>
                {
                    var buf = i == s.CurrentIndex ? s.Current! : s.PageForSave(i);
                    return SpeckDetector.Detect(buf, p.XDpi, p.YDpi, size, region, cts.Token);
                }, cts.Token);
                if (cts.IsCancellationRequested) return;
                _found[i] = list;
                _excluded[i] = new HashSet<int>();
                done++;
                if (all) SetBusy($"すべてのページを調べています… {done} / {pageList.Count}", done, pageList.Count);
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            Log.Error("汚れの検出でエラー", ex);
            AutoHint.Text = "汚れを調べられませんでした。";
        }
        finally
        {
            if (all && cts == _autoCts) SetBusy(null);
        }
        if (cts == _autoCts) UpdateAutoView();
    }

    void ToggleMarker(int index)
    {
        if (_s == null || !_excluded.TryGetValue(_s.CurrentIndex, out var set)) return;
        if (!set.Remove(index)) set.Add(index);
        UpdateAutoView();
    }

    int ActiveCount(int page) => _found.TryGetValue(page, out var l) ? l.Count - _excluded[page].Count : 0;

    void UpdateAutoView()
    {
        if (!_auto || _s == null) return;
        int cur = _s.CurrentIndex;
        Overlay.Markers = _found.TryGetValue(cur, out var list) ? list : Array.Empty<PixelRect>();
        Overlay.Excluded = _excluded.TryGetValue(cur, out var ex) ? ex : new HashSet<int>();
        Overlay.InvalidateVisual();

        int total = _found.Keys.Sum(ActiveCount);
        AutoCount.Text = total.ToString();
        bool all = ScopeAll.IsChecked == true && _s.File.Pages.Count > 1;
        AutoCountSub.Visibility = all ? Visibility.Visible : Visibility.Collapsed;
        AutoCountSub.Text = $"全{_s.File.Pages.Count}ページの合計（このページは {ActiveCount(cur)} 個）";
        AutoPageNav.Visibility = all ? Visibility.Visible : Visibility.Collapsed;
        AutoPageText.Text = $"{cur + 1} / {_s.File.Pages.Count}";
        AutoApply.IsEnabled = total > 0 && !_busy;
        if (_found.Count > 0 && total == 0 && list != null)
            AutoHint.Text = list.Count == 0 ? "消す点は見つかりませんでした。大きさを変えると見つかることがあります。" : "すべての印を外しました。";
        else if (_found.Count > 0)
            AutoHint.Text = "残したい点は、印をクリックすると外せます。";
    }

    async void AutoApply_Click(object sender, RoutedEventArgs e)
    {
        if (_s == null || _busy) return;
        var s = _s;
        var targets = _found.Where(kv => ActiveCount(kv.Key) > 0)
            .ToDictionary(kv => kv.Key, kv => kv.Value.Where((_, i) => !_excluded[kv.Key].Contains(i)).ToList());
        if (targets.Count == 0) return;
        SetBusy("点を消しています…");
        var rec = s.History.Begin("自動の汚れ取り");
        PixelRect currentArea = default;
        try
        {
            await Task.Run(() =>
            {
                foreach (var (page, specks) in targets)
                {
                    s.EditPage(page, buf =>
                    {
                        foreach (var sp in specks)
                        {
                            var r = SpeckDetector.EraseRect(sp).Intersect(buf.Bounds);
                            rec.Touch(page, buf, r);
                            buf.FillWhite(r);
                            if (page == s.CurrentIndex) currentArea = currentArea.Union(r);
                        }
                    });
                }
            });
            s.History.Commit(rec);
            Log.Info($"自動の汚れ取り: {targets.Values.Sum(l => l.Count)}個 / {targets.Count}ページ");
        }
        catch (Exception ex)
        {
            s.History.Commit(rec);
            Log.Error("自動の汚れ取りでエラー", ex);
            MessageDialog.Show(this, "自動の汚れ取り", "途中でエラーが起きました", "「元に戻す」で、消した点を戻せます。\n" + ex.Message, "OK");
        }
        finally
        {
            SetBusy(null);
        }
        if (!currentArea.IsEmpty) UpdateView(currentArea);
        foreach (var page in targets.Keys)
        {
            _pages[page].Changed = true;
            _ = RefreshThumbAsync(page);
        }
        ExitAuto(apply: true);
    }

    void AutoCancel_Click(object sender, RoutedEventArgs e) => ExitAuto(apply: false);

    // ================================================================ 画面の状態

    void SetBusy(string? text, int value = -1, int max = 0)
    {
        _busy = text != null;
        BusyLayer.Visibility = _busy ? Visibility.Visible : Visibility.Collapsed;
        if (text != null)
        {
            BusyText.Text = text;
            BusyProgress.IsIndeterminate = value < 0 || max <= 0;
            if (!BusyProgress.IsIndeterminate) { BusyProgress.Maximum = max; BusyProgress.Value = value; }
        }
        Toolbar.IsEnabled = !_busy;
        ToolCard.IsEnabled = !_busy && _s != null && _s.Editable;
        AutoCard.IsEnabled = !_busy;
    }

    void UpdateUi()
    {
        bool has = _s != null;
        bool editable = has && _s!.Editable;
        EmptyState.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
        PageHost.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        ZoomBar.Visibility = has ? Visibility.Visible : Visibility.Collapsed;

        Toolbar.Visibility = _auto ? Visibility.Collapsed : Visibility.Visible;
        AutoHeader.Visibility = _auto ? Visibility.Visible : Visibility.Collapsed;
        PagesCard.Visibility = has && !_auto ? Visibility.Visible : Visibility.Collapsed;
        PagesColumn.Width = new GridLength(_auto ? 0 : 148);
        ToolCard.Visibility = has && !_auto ? Visibility.Visible : Visibility.Collapsed;
        AutoCard.Visibility = _auto ? Visibility.Visible : Visibility.Collapsed;
        ToolCard.IsEnabled = editable && !_busy;
        if (!_auto) AutoPageNav.Visibility = Visibility.Collapsed;

        EraserPanel.Visibility = _tool == Tool.Eraser ? Visibility.Visible : Visibility.Collapsed;
        RangePanel.Visibility = _tool == Tool.Range ? Visibility.Visible : Visibility.Collapsed;
        UpdateDrawPanel();
        RangeApply.IsEnabled = _selection is { IsEmpty: false } && editable;
        RangeHint.Text = _selection is { IsEmpty: false }
            ? "画像のサイズは変わりません。Delete キーでも消せます。"
            : "ページ上をドラッグして範囲を囲んでください。画像のサイズは変わりません。";

        SaveButton.IsEnabled = editable;
        SaveAsButton.IsEnabled = editable;
        PrintButton.IsEnabled = has;
        RotateLeftButton.IsEnabled = RotateRightButton.IsEnabled = RotateMoreButton.IsEnabled = editable;
        UndoButton.IsEnabled = editable && _s!.History.CanUndo;
        RedoButton.IsEnabled = editable && _s!.History.CanRedo;
        UndoButton.ToolTip = UndoButton.IsEnabled ? $"元に戻す：{_s!.History.PeekUndo!.Label}（Ctrl+Z）" : "元に戻す（Ctrl+Z）";
        RedoButton.ToolTip = RedoButton.IsEnabled ? $"やり直し：{_s!.History.PeekRedo!.Label}（Ctrl+Y）" : "やり直し（Ctrl+Y）";

        PageSurface.Cursor = !editable ? null : _auto ? (ScopeRect.IsChecked == true ? Cursors.Cross : null)
                           : _tool == Tool.Eraser ? Cursors.None : _tool == Tool.Text ? Cursors.IBeam : Cursors.Cross;

        ReadOnlyBanner.Visibility = has && !editable ? Visibility.Visible : Visibility.Collapsed;
        if (has && !editable) ReadOnlyText.Text = $"編集できません：{_s!.File.UnsupportedReason} 表示と印刷だけできます。";

        Title = !has ? "TIF編集"
            : $"{Path.GetFileName(_s!.File.Path)}{(_s.HasChanges ? "（未保存の変更あり）" : "")} - TIF編集";

        InfoChips.Children.Clear();
        if (has && _s!.CurrentIndex >= 0)
        {
            var p = _s.CurrentInfo;
            AddChip($"ページ {_s.CurrentIndex + 1} / {_s.File.Pages.Count}");
            AddChip(p.PaperLabel);
            AddChip(_s.KindChanged(_s.CurrentIndex) ? $"カラー（{p.ColorLabel}から変更）" : p.ColorLabel);
            AddChip(p.DpiLabel);
            AddChip(p.CompressionLabel);
        }
        if (_statusFlash != null)
            InfoChips.Children.Add(new TextBlock { Text = _statusFlash, Foreground = (Brush)FindResource("Accent"), FontSize = 13, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
    }

    void AddChip(string text) => InfoChips.Children.Add(new Border
    {
        Style = (Style)FindResource("ChipText"),
        Child = new TextBlock { Text = text, FontSize = 12.5, Foreground = (Brush)FindResource("SubText") },
    });

    string? _statusFlash;
    async void FlashStatus(string text)
    {
        _statusFlash = text;
        UpdateUi();
        await Task.Delay(3000);
        if (_statusFlash == text) { _statusFlash = null; UpdateUi(); }
    }

    // ================================================================ キー操作

    async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var mod = Keyboard.Modifiers;
        bool ctrl = mod.HasFlag(ModifierKeys.Control), shift = mod.HasFlag(ModifierKeys.Shift);
        if (_busy) { e.Handled = e.Key != Key.System; return; }
        if (_textBox != null && _textBox.IsKeyboardFocusWithin)
        {
            // 文字の入力中は、入力欄にキーを渡す（確定・取り消し・保存・印刷だけ受け付ける）
            if (e.Key == Key.Escape) { CancelText(); e.Handled = true; return; }
            if (e.Key == Key.Enter && ctrl) { CommitText(); e.Handled = true; return; }
            if (!(ctrl && e.Key is Key.S or Key.P)) return;
            CommitText();
        }
        switch (e.Key)
        {
            case Key.O when ctrl: e.Handled = true; Open_Click(this, e); break;
            case Key.S when ctrl && shift: e.Handled = true; await SaveAsFlowAsync(); break;
            case Key.S when ctrl: e.Handled = true; await SaveFlowAsync(); break;
            case Key.P when ctrl: e.Handled = true; Print_Click(this, e); break;
            case Key.R when ctrl && !_auto: e.Handled = true; await RotateAsync(1, false); break;
            case Key.L when ctrl && !_auto: e.Handled = true; await RotateAsync(-1, false); break;
            case Key.Z when ctrl && !_auto: e.Handled = true; await ApplyHistoryAsync(false); break;
            case Key.Y when ctrl && !_auto: e.Handled = true; await ApplyHistoryAsync(true); break;
            case Key.OemPlus or Key.Add when ctrl: e.Handled = true; ZoomStep(1); break;
            case Key.OemMinus or Key.Subtract when ctrl: e.Handled = true; ZoomStep(-1); break;
            case Key.D0 or Key.NumPad0 when ctrl: e.Handled = true; _fit = true; ApplyZoom(); break;
            case Key.PageDown: e.Handled = true; await GoPageAsync(1); break;
            case Key.PageUp: e.Handled = true; await GoPageAsync(-1); break;
            case Key.Delete when _tool == Tool.Range && !_auto: e.Handled = true; ApplyRange(); break;
            case Key.Escape:
                if (_textBox != null) { CancelText(); e.Handled = true; }
                else if (_auto) { ExitAuto(apply: false); e.Handled = true; }
                else if (_selection != null) { _selection = null; Overlay.Selection = null; Overlay.InvalidateVisual(); UpdateUi(); e.Handled = true; }
                break;
        }
    }

    // ================================================================ 新しい版のお知らせ

    string? _updateFolder;

    async Task CheckUpdateAsync()
    {
        try
        {
            var info = await Task.Run(UpdateChecker.Check).WaitAsync(TimeSpan.FromSeconds(8));
            if (info == null) return;
            _updateFolder = info.Value.folder;
            UpdateText.Text = $"新しい版（{info.Value.version}）があります。配布フォルダから入れ替えてください。今のバージョンは {AppPaths.ShortVersion} です。";
            UpdateBanner.Visibility = Visibility.Visible;
        }
        catch (Exception ex) { Log.Warn("新しい版の確認に失敗: " + ex.Message); }
    }

    void UpdateOpen_Click(object sender, RoutedEventArgs e)
    {
        if (_updateFolder == null) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_updateFolder}\"") { UseShellExecute = true }); }
        catch (Exception ex) { Log.Warn("配布フォルダを開けない: " + ex.Message); }
    }

    void UpdateClose_Click(object sender, RoutedEventArgs e) => UpdateBanner.Visibility = Visibility.Collapsed;
}
