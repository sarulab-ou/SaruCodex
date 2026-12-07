using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SaruCodex.Core;
using SaruCodex.Core.Updates;

namespace SaruCodex.App;

public partial class UpdateWindow : Window
{
    public static Version CurrentVersion
    {
        get { var value = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 1, 0); return new Version(value.Major, value.Minor, value.Build); }
    }
    private readonly GithubUpdateClient _client = new();
    private readonly MainWindow _main;
    private readonly CancellationTokenSource _lifetime = new();
    private UpdateOffer? _offer;
    private bool _busy, _closed;

    public UpdateWindow(MainWindow main)
    {
        _main = main;
        InitializeComponent();
        VersionLabel.Text = $"現在のバージョン: {CurrentVersion}　/　Windows x64";
        Loaded += async (_, _) => await CheckAsync();
        Closed += (_, _) => { _closed = true; _lifetime.Cancel(); _client.Dispose(); };
    }
    private async void Check_Click(object sender, RoutedEventArgs e) => await CheckAsync();
    private async Task CheckAsync()
    {
        if (_busy) return;
        SetBusy(true);
        _offer = null;
        StatusLabel.Text = "GitHubで公開済みの安定版を確認しています…";
        try
        {
            var result = await _client.CheckAsync(CurrentVersion, _lifetime.Token);
            if (_closed) return;
            _offer = result.Offer;
            StatusLabel.Text = _offer is not null
                ? $"新しいバージョン {_offer.Version} が利用できます（{_offer.Bytes / 1024.0 / 1024:0.0} MB）。\n\n更新ファイルをダウンロード・検証した後、SaruCodexを終了してインストーラーを開きます。インストーラーの案内に従って更新してください。\n\n配布元: sarulab-ou/SaruCodex。コード署名はありません。"
                : result.HasPublishedReleases ? "新しい更新はありません。現在のバージョンを引き続き利用できます。"
                : "公開済みの安定版リリースはまだ取得できません。\n初回公開前、またはリポジトリが公開されていない場合は更新できません。現在のアプリはそのまま利用できます。";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_closed) ShowFailure(ex); }
        finally { if (!_closed) SetBusy(false); }
    }
    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _offer is null) return;
        var offer = _offer;
        SetBusy(true);
        Progress.IsIndeterminate = false;
        StatusLabel.Text = "更新ファイルをダウンロード・検証しています。閉じると中止できます。";
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SaruCodex", "updates", Guid.NewGuid().ToString("N"));
            var progress = new Progress<int>(percent => { if (!_closed) Progress.Value = percent; });
            var installer = await _client.DownloadAsync(offer, directory, progress, _lifetime.Token);
            await _client.VerifyDownloadedAsync(offer, installer, _lifetime.Token);
            _lifetime.Token.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(installer) { UseShellExecute = true, WorkingDirectory = directory };
            start.ArgumentList.Add("/WAITPID=" + Environment.ProcessId);
            using var process = Process.Start(start) ?? throw new IntegrationException("更新インストーラーを起動できませんでした。");
            Close();
            _main.Quit();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_closed) ShowFailure(ex); }
        finally { if (!_closed) SetBusy(false); }
    }
    private void ShowFailure(Exception ex) => StatusLabel.Text = ex is IntegrationException ? ex.Message : "更新処理に失敗しました。ネットワーク接続と保存先の空き容量を確認して再試行してください。";
    private void SetBusy(bool busy)
    {
        _busy = busy;
        CheckButton.IsEnabled = !busy;
        InstallButton.IsEnabled = !busy && _offer is not null;
        Progress.IsIndeterminate = busy;
        if (!busy) Progress.Value = 0;
    }
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
