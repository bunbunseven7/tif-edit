using System.IO;
using System.Windows;
using TifEdit.Core;

namespace TifEdit.Dialogs;

public enum SaveChoice { Cancel, Overwrite, SaveAs, Save }

/// <summary>上書き保存の確認（別名保存では「保存の設定」として使う）。</summary>
public partial class SaveConfirmWindow : Window
{
    public SaveChoice Choice { get; private set; } = SaveChoice.Cancel;
    public SaveOptions Options => new()
    {
        RemoveMetadata = RemoveMeta.IsChecked == true,
        JpegAsLzw = JpegLzw.IsChecked == true,
    };

    public SaveConfirmWindow(EditSession s, string? saveAsTarget)
    {
        InitializeComponent();
        var file = s.File;
        int n = file.Pages.Count;
        string changed = s.ChangedPages.Count == 0 ? "なし"
            : string.Join("・", s.ChangedPages.Take(8).Select(i => (i + 1).ToString())) + (s.ChangedPages.Count > 8 ? "…" : "") + "ページ目";
        ChangedText.Text = $"{changed}（全{n}ページを保存）";

        if (saveAsTarget != null)
        {
            Title = "別名で保存";
            Heading.Text = "新しいファイルに保存します";
            Lead.Text = "元のファイルは変更されず、消す前の内容がそのまま残ります。";
            FileText.Text = Path.GetFileName(saveAsTarget);
            SaveAsButton.Visibility = Visibility.Collapsed;
            OkButton.Content = "保存する";
        }
        else
        {
            FileText.Text = Path.GetFileName(file.Path);
        }

        // 付加情報の一覧（確認してから削除できるように）
        var items = file.Pages.SelectMany(p => p.TextTags)
            .GroupBy(kv => kv.Key).Select(g => $"{TiffFile.TextTagName(g.Key)}「{Shorten(g.First().Value)}」").ToList();
        var others = file.Pages.SelectMany(p => p.OtherInfo).Distinct().ToList();
        if (items.Count == 0 && others.Count == 0) MetaList.Text = "このファイルには付加情報はありません。";
        else
        {
            var text = items.Count > 0 ? "含まれている情報：" + string.Join("、", items) : "";
            if (others.Count > 0)
                text += (text.Length > 0 ? "\n" : "") + $"{string.Join("・", others)} は、消す前の内容が残るおそれがあるため、常に削除します。";
            MetaList.Text = text;
        }

        JpegPanel.Visibility = file.IsJpeg ? Visibility.Visible : Visibility.Collapsed;
        if (file.HasOldJpeg)
        {
            JpegTitle.Text = "保存の形式（このファイルは古い形式のJPEG圧縮です）";
            JpegNote.Visibility = Visibility.Visible;
        }

        // 色を描いて、白黒・グレーからカラーになるページ
        var kindPages = s.KindChangedPages.ToList();
        if (kindPages.Count > 0)
        {
            var parts = kindPages.Take(8).Select(i =>
            {
                var p = file.Pages[i];
                var f = TiffFile.PlanOutput(p, s.KindOf(i)!.Value, new SaveOptions { JpegAsLzw = true });
                string comp = f.Compression != p.Compression ? $"、{p.CompressionLabel}→{TiffFile.CompressionName(f.Compression)}" : "";
                return $"{i + 1}ページ目（{p.ColorLabel}→カラー{comp}）";
            });
            KindText.Text = string.Join("・", parts) + (kindPages.Count > 8 ? "…" : "") + "\n色をつけたため、カラーで保存します。ファイルは大きくなります。";
            KindLabel.Visibility = KindText.Visibility = Visibility.Visible;
        }
    }

    static string Shorten(string s) => s.Length > 24 ? s[..24] + "…" : s;

    void Ok_Click(object sender, RoutedEventArgs e)
    {
        Choice = Title == "別名で保存" ? SaveChoice.Save : SaveChoice.Overwrite;
        DialogResult = true;
    }

    void SaveAs_Click(object sender, RoutedEventArgs e)
    {
        Choice = SaveChoice.SaveAs;
        DialogResult = true;
    }
}
