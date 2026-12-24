using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace TifEdit.Dialogs;

/// <summary>確認・お知らせの窓（上書き保存の確認と同じデザイン）。押したボタンの番号を返す。閉じたら -1。</summary>
public sealed class MessageDialog : Window
{
    int _result = -1;

    MessageDialog(string title, string heading, string body, string[] buttons, int primary, int cancel)
    {
        Style = (Style)Application.Current.FindResource("DialogWindow");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Title = title;
        Width = 520;
        SizeToContent = SizeToContent.Height;

        var root = new StackPanel { Margin = new Thickness(32, 28, 32, 24) };
        root.Children.Add(new TextBlock { Text = heading, FontSize = 20, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) });
        root.Children.Add(new TextBlock { Text = body, FontSize = 14, TextWrapping = TextWrapping.Wrap, LineHeight = 22, Foreground = (System.Windows.Media.Brush)FindResource("SubText") });

        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 28, 0, 0) };
        for (int i = 0; i < buttons.Length; i++)
        {
            int idx = i;
            var b = new Button
            {
                Content = buttons[i],
                MinWidth = 96,
                Margin = new Thickness(10, 0, 0, 0),
                Style = (Style)FindResource(i == primary ? "PrimaryButton" : "SecondaryButton"),
                IsDefault = i == primary,
                IsCancel = i == cancel,
            };
            b.Click += (_, _) => { _result = idx; Close(); };
            bar.Children.Add(b);
        }
        root.Children.Add(bar);
        Content = root;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    public static int Show(Window? owner, string title, string heading, string body, params string[] buttons)
        => ShowCore(owner, title, heading, body, buttons, buttons.Length - 1, buttons.Length > 1 ? buttons.Length - 2 : 0);

    public static int ShowCore(Window? owner, string title, string heading, string body, string[] buttons, int primary, int cancel)
    {
        var d = new MessageDialog(title, heading, body, buttons, primary, cancel);
        if (owner != null && owner.IsLoaded) d.Owner = owner;
        else d.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        d.ShowDialog();
        return d._result;
    }
}
