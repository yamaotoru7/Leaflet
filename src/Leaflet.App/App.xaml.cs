using System.Windows;
using System.Windows.Threading;

namespace Leaflet.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        AppLog.Started();
        // One broken file must not take the whole viewer down: report and keep running.
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Error("見届けられなかったタスクの例外", args.Exception);
            args.SetObserved();
        };
        // On another thread nothing can be caught: say why the app is going down before it does.
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            AppLog.Error(args.IsTerminating ? "未処理の例外で終了します" : "未処理の例外", (args.ExceptionObject as Exception) ?? new Exception(args.ExceptionObject?.ToString()));
        SessionEnding += (_, args) => AppLog.Write($"Windows の{(args.ReasonSessionEnding == ReasonSessionEnding.Shutdown ? "シャットダウン" : "サインアウト")}で閉じます");
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppLog.Ended();
        base.OnExit(e);
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        AppLog.Error("画面のスレッドの例外（続行）", e.Exception);
        MessageBox.Show(e.Exception.Message, "Leaflet", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
