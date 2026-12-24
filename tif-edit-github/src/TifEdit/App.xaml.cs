using System.Windows;
using System.Windows.Threading;
using TifEdit.Core;

namespace TifEdit;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUiException;
        AppDomain.CurrentDomain.UnhandledException += (_, a) => Log.Error("予期しないエラー（終了）", a.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, a) => { Log.Error("バックグラウンドのエラー", a.Exception); a.SetObserved(); };

        Log.Info("起動");
        Log.Prune();
        TempStore.CleanupLeftovers();

        var w = new MainWindow();
        MainWindow = w;
        w.Show();
        if (e.Args.Length > 0) w.OpenFromCommandLine(e.Args[0]);
    }

    bool _inErrorDialog;

    void OnUiException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("画面の処理でエラー", e.Exception);
        e.Handled = true;
        if (_inErrorDialog) return;
        _inErrorDialog = true;
        try
        {
            Dialogs.MessageDialog.Show(MainWindow, "エラー", "思わぬエラーが起きました",
                $"作業は続けられます。続けて起きるときは、画面右下のバージョン番号とあわせて担当者に連絡してください。\n\n{e.Exception.Message}",
                "OK");
        }
        catch (Exception ex)
        {
            Log.Error("エラー表示に失敗", ex);
            MessageBox.Show(e.Exception.Message, "TIF編集 - エラー", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { _inErrorDialog = false; }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log.Info("終了");
        base.OnExit(e);
    }
}
