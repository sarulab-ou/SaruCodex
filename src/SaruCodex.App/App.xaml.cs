using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace SaruCodex.App;

public partial class App : Application
{
    private Mutex? _instance;
    private Mutex? _installGuard;
    private EventWaitHandle? _show;
    private readonly CancellationTokenSource _shutdown = new();
    private bool _ownsMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        var name = @"Local\SaruCodex." + sid;
        _instance = new Mutex(true, name, out _ownsMutex);
        _show = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".Show");
        if (!_ownsMutex)
        {
            _show.Set();
            Shutdown();
            return;
        }
        _installGuard = new Mutex(false, @"Local\SaruCodex.InstallGuard");
        var window = new MainWindow();
        MainWindow = window;
        // Acknowledge successful WPF window initialization to the temporary updater.
        // Only a random named event is accepted; command-line input cannot choose a file to write.
        window.Loaded += (_, _) => SignalUpdateStarted(e.Args);
        window.Show();
        if (Array.Exists(e.Args, value => value == "--update-rolled-back"))
            MessageBox.Show(window, "更新できなかったため、元のバージョンへ復元しました。ヘルプから更新を確認し直してください。", "SaruCodex の更新", MessageBoxButton.OK, MessageBoxImage.Information);
        if (Array.Exists(e.Args, value => value == "--background")) window.Hide();
        _ = Task.Run(() =>
        {
            var waits = new WaitHandle[] { _show, _shutdown.Token.WaitHandle };
            while (WaitHandle.WaitAny(waits) == 0)
                Dispatcher.BeginInvoke(() => ((MainWindow)MainWindow).RestoreWindow());
        });
    }

    private static void SignalUpdateStarted(string[] args)
    {
        int index = Array.IndexOf(args, "--update-started-event");
        if (index < 0 || index + 1 >= args.Length || !Guid.TryParseExact(args[index + 1], "N", out var nonce)) return;
        try
        {
            using var ready = EventWaitHandle.OpenExisting(@"Local\SaruCodex.UpdateStarted." + nonce.ToString("N"));
            ready.Set();
        }
        catch (WaitHandleCannotBeOpenedException) { }
        catch (UnauthorizedAccessException) { }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        if (MainWindow is MainWindow window) window.AllowSessionExit();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _shutdown.Cancel();
        // The process owns only SaruCodex synchronization objects; it never stops Codex.
        if (_ownsMutex) _instance?.ReleaseMutex();
        _instance?.Dispose();
        _installGuard?.Dispose();
        base.OnExit(e);
    }
}
