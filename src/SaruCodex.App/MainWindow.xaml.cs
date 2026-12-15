using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using SaruCodex.Core;
using SaruCodex.Core.History;
using Forms = System.Windows.Forms;

namespace SaruCodex.App;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings = AppSettings.Load();
    private HistorySourceSession _codexSession;
    private HistorySourceSession? _chatGptSession;
    private string? _chatGptScope;
    private string? _chatGptDiscoveryError;
    private bool _settingAccounts;
    private DateTimeOffset? _lastAttempt;
    private readonly IChatLauncher _launcher = new WindowsChatLauncher();
    private readonly ChatGridController _gridController;
    private MessagePreviewController _messagePreviews;
    private MessagePreviewCell? _selectedMessage;
    private readonly DispatcherTimer _messageTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly Forms.NotifyIcon _tray;
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(60) };
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer _expiryTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private CancellationTokenSource? _operation;
    private bool _ready, _busy, _closed, _hotkeyRegistered, _exiting, _settingStartup;
    private bool _startupEnabled;
    private HwndSource? _hwndSource;
    private UpdateWindow? _updateWindow;

    public MainWindow()
    {
        _codexSession = new HistorySourceSession(new SqliteHistoryProvider(_settings.CodexHome));
        _messagePreviews = new MessagePreviewController(new RolloutMessageProvider(_settings.CodexHome));
        InitializeComponent();
        _gridController = new ChatGridController(ChatGrid, StatusColumn);
        SearchBox.LostKeyboardFocus += (_, _) => _gridController.CancelSearchNavigation();
        Activated += (_, _) => FocusSelectedChat();
        Width = Math.Clamp(_settings.Width, MinWidth, Math.Max(MinWidth, SystemParameters.WorkArea.Width));
        Height = Math.Clamp(_settings.Height, MinHeight, Math.Max(MinHeight, SystemParameters.WorkArea.Height));
        _gridController.RestoreColumnWidths(_settings.ColumnWidthsById, _settings.ColumnWidths);
        AutoBox.IsChecked = _settings.AutoRefresh;
        HotkeyBox.IsChecked = _settings.GlobalShortcut;
        try { StartupBox.IsChecked = _startupEnabled = LoginStartup.IsEnabled(); }
        catch (Exception) { StartupBox.IsEnabled = false; }
        using var iconStream = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/SaruCodex.ico")).Stream;
        _tray = new Forms.NotifyIcon { Icon = new System.Drawing.Icon(iconStream), Text = "SaruCodex — チャット一覧", Visible = true };
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("一覧を表示", null, (_, _) => Dispatcher.Invoke(RestoreWindow));
        menu.Items.Add("一覧を再読み込み", null, (_, _) => Dispatcher.Invoke(async () => await LoadAsync(false)));
        menu.Items.Add("更新を確認…", null, (_, _) => Dispatcher.Invoke(ShowUpdate));
        menu.Items.Add("SaruCodexを終了", null, (_, _) => Dispatcher.Invoke(Quit));
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => Dispatcher.Invoke(RestoreWindow);
        _tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) Dispatcher.Invoke(RestoreWindow); };
        _searchTimer.Tick += async (_, _) => { _searchTimer.Stop(); await LoadAsync(false); };
        _refreshTimer.Tick += async (_, _) => { if (!_busy && AutoBox.IsChecked == true) await LoadAsync(false); };
        _expiryTimer.Tick += (_, _) => Render();
        _messageTimer.Tick += async (_, _) =>
        {
            _messageTimer.Stop();
            if (!_closed && IsVisible) await _messagePreviews.LoadVisibleAsync(VisibleRows(ChatGrid).Select(row => row.Record.Key).ToArray());
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) ScheduleMessageRead();
            else { _gridController.CancelSearchNavigation(); _messageTimer.Stop(); _ = _messagePreviews.LoadVisibleAsync(Array.Empty<string>()); }
        };
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) Hide(); };
        SourceInitialized += (_, _) =>
        {
            _hwndSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _hwndSource?.AddHook(WindowProc);
            SetHotkey();
        };
        Loaded += async (_, _) =>
        {
            _ready = true;
            _refreshTimer.Start(); _expiryTimer.Start();
            await LoadAsync(false);
        };
    }

    private ViewFilter Filter => FilterBox.SelectedValue is ViewFilter filter ? filter : ViewFilter.All;
    private SourceFilter Sources => SourceBox.SelectedValue is SourceFilter source ? source : SourceFilter.All;
    private async Task LoadAsync(bool more)
    {
        if (_closed || !_ready || (more && _busy)) return;
        _searchTimer.Stop();
        _operation?.Cancel();
        var operation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        _operation = operation;
        _lastAttempt = DateTimeOffset.Now;
        if (!more) _messagePreviews.Invalidate();
        _busy = true;
        RefreshButton.IsEnabled = false; MoreButton.IsEnabled = false;
        CountLabel.Text = "読み取り中…";
        var query = new HistoryQuery(SearchBox.Text, Filter == ViewFilter.Archived ? ArchiveFilter.Archived : ArchiveFilter.Current,
            SubagentsBox.IsChecked == true, 100);
        try
        {
            // Each source owns its page/cursor/freshness. One unavailable source cannot erase the other.
            await Task.WhenAll(LoadCodexAsync(query, more, operation), LoadChatGptAsync(query, more, operation));
        }
        finally
        {
            if (_operation == operation && !_closed)
            {
                _busy = false;
                RefreshButton.IsEnabled = true;
                Render();
                _gridController.CompleteSearchNavigation(IsActive && IsVisible && SearchBox.IsKeyboardFocusWithin);
            }
            operation.Dispose();
            if (_operation == operation) _operation = null;
        }
    }

    private async Task LoadCodexAsync(HistoryQuery query, bool more, CancellationTokenSource operation)
    {
        var session = _codexSession;
        if (!more || (Sources != SourceFilter.ChatGpt && session.CanReadMore))
            await session.LoadAsync(query, more, () => _settings.GetPinnedIds(ChatSource.Codex), operation.Token);
        if (_operation == operation && !_closed) Render();
    }

    private async Task LoadChatGptAsync(HistoryQuery query, bool more, CancellationTokenSource operation)
    {
        if (more && Sources == SourceFilter.Codex) return;
        try
        {
            var accounts = await ChatGptCatalogProvider.ReadAccountsAsync(_settings.CodexHome, operation.Token).WaitAsync(operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            if (_operation != operation) return;
            UpdateAccounts(accounts);
            var scope = _settings.ChatGptAccountScope;
            if (scope is null && accounts.Count == 1) scope = accounts[0].HostId;
            if (scope is null || !accounts.Any(account => account.HostId == scope))
            {
                _chatGptSession = null; _chatGptScope = null;
                _chatGptDiscoveryError = accounts.Count == 0 ? "ローカルキャッシュがありません。既存CodexのChatGPT表示とログインを確認してください。"
                    : scope is null ? "複数のキャッシュがあります。表示するChatGPTキャッシュを選択してください。"
                    : "選択したキャッシュが見つかりません。別のキャッシュへは自動で切り替えません。";
                return;
            }
            _chatGptDiscoveryError = null;
            if (_chatGptSession is null || _chatGptScope != scope)
            {
                _chatGptScope = scope;
                _chatGptSession = new HistorySourceSession(new ChatGptCatalogProvider(_settings.CodexHome, scope));
                more = false;
            }
            var session = _chatGptSession;
            if (!more || session.CanReadMore)
                await session.LoadAsync(query, more, () => _settings.GetPinnedIds(ChatSource.ChatGpt, scope), operation.Token);
        }
        catch (OperationCanceledException)
        {
            if (_operation == operation) _chatGptDiscoveryError = "キャッシュの読み取りがタイムアウトしました。";
        }
        catch (Exception ex)
        {
            if (_operation == operation) _chatGptDiscoveryError = ex is IntegrationException ? ex.Message : "ローカルキャッシュを取得できません。保存先とアクセス権を確認してください。";
        }
        finally { if (_operation == operation && !_closed) Render(); }
    }

    private void UpdateAccounts(IReadOnlyList<ChatGptAccount> accounts)
    {
        var choices = new List<ChatGptAccountChoice> { new(null, "自動（キャッシュが1件の場合）") };
        choices.AddRange(accounts.Select(account => new ChatGptAccountChoice(account.HostId, account.Label)));
        if (_settings.ChatGptAccountScope is { } scope && !accounts.Any(account => account.HostId == scope))
            choices.Add(new(scope, "前回選択したキャッシュ（未検出）"));
        _settingAccounts = true;
        try
        {
            if (AccountBox.ItemsSource is not IEnumerable<ChatGptAccountChoice> old || !old.SequenceEqual(choices))
                AccountBox.ItemsSource = choices;
            AccountBox.SelectedItem = choices.First(choice => choice.HostId == _settings.ChatGptAccountScope);
            AccountPanel.Visibility = accounts.Count > 1 || _settings.ChatGptAccountScope is not null ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _settingAccounts = false; }
    }

    private void Source_Changed(object sender, SelectionChangedEventArgs e) { if (_ready) Render(); }
    private void Account_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _settingAccounts || AccountBox.SelectedItem is not ChatGptAccountChoice choice) return;
        _settings.ChatGptAccountScope = choice.HostId;
        _chatGptSession = null; _chatGptScope = null; _chatGptDiscoveryError = null;
        SaveSettings(); ScheduleQuery(); Render();
    }

    private void Render()
    {
        if (_closed || !_ready) return;
        var now = DateTimeOffset.Now;
        var recentCutoff = now.AddHours(-1);
        bool UpdatedWithinHour(ChatRecord chat) => chat.UpdatedAt >= recentCutoff && chat.UpdatedAt <= now;
        var codexRows = _codexSession.Chats.Select(chat => new ChatRow(chat, _codexSession.Error is not null, _settings.IsPinned(chat),
            _messagePreviews.GetCell(chat, _codexSession.Error is not null), UpdatedWithinHour(chat)));
        var webRows = (_chatGptSession?.Chats ?? Array.Empty<ChatRecord>()).Select(chat =>
            new ChatRow(chat, _chatGptDiscoveryError is not null || _chatGptSession?.Error is not null, _settings.IsPinned(chat),
                _messagePreviews.GetCell(chat, _chatGptDiscoveryError is not null || _chatGptSession?.Error is not null), UpdatedWithinHour(chat)));
        var loaded = codexRows.Concat(webRows).DistinctBy(row => row.Record.Key, StringComparer.Ordinal)
            .Where(row => Sources == SourceFilter.All || (Sources == SourceFilter.Codex ? row.Record.Source == ChatSource.Codex : row.Record.Source == ChatSource.ChatGpt)).ToArray();
        var rows = loaded.Where(row => ChatMerge.Matches(row.Record, SearchBox.Text, Filter, SubagentsBox.IsChecked == true, now)).ToArray();
        _gridController.SetRows(rows);
        _messagePreviews.Prune(rows.Select(row => row.Record.Key));
        ScheduleMessageRead();
        var errors = new List<string>();
        if (Sources != SourceFilter.ChatGpt && _codexSession.Error is { } codexError) errors.Add("Codex: " + codexError);
        var webError = _chatGptDiscoveryError ?? _chatGptSession?.Error;
        if (Sources != SourceFilter.Codex && webError is not null && (_chatGptSession?.FetchedAt is not null || Sources == SourceFilter.ChatGpt)) errors.Add("ChatGPT: " + webError);
        HistoryErrorBanner.Visibility = errors.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        HistoryErrorTitle.Text = "! 一部の履歴を取得できません — 前回の行は取得元に「前回」と表示します";
        HistoryErrorDetail.Text = string.Join("\n", errors);
        string Stamp(DateTimeOffset? at) => at?.ToString("yyyy/MM/dd HH:mm:ss") ?? "未取得";
        FetchedLabel.Text = $"Codex 最終取得: {Stamp(_codexSession.FetchedAt)}　{_codexSession.SourceDescription}\n"
            + $"ChatGPT キャッシュ確認: {Stamp(_chatGptSession?.FetchedAt)}　"
            + (webError is not null ? webError : Filter == ViewFilter.Archived ? "アーカイブは取得対象外です。" : "最近の未アーカイブ履歴。全履歴・クラウド上の最新状態は未確認です。");
        var moreAvailable = (Sources != SourceFilter.ChatGpt && _codexSession.CanReadMore)
            || (Sources != SourceFilter.Codex && _chatGptDiscoveryError is null && _chatGptSession?.CanReadMore == true);
        var unavailable = (Sources != SourceFilter.ChatGpt && _codexSession.Error is not null) || (Sources != SourceFilter.Codex && webError is not null);
        CountLabel.Text = _busy ? $"読み取り中… 表示 {rows.Length} 件" : $"表示 {rows.Length} 件 / 読込 {loaded.Length} 件　{(unavailable ? "一部未取得" : moreAvailable ? "次のページあり" : "取得範囲の終端")}（全履歴件数ではありません）";
        MoreButton.IsEnabled = !_busy && moreAvailable;
        EmptyLabel.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyLabel.Text = "該当するチャットがありません。検索条件・履歴フォルダを確認してください。";
    }

    public void RestoreWindow() => RestoreWindow(maximize: false);

    private void ScheduleMessageRead()
    {
        if (!_ready || _closed || !IsVisible) return;
        _messageTimer.Stop(); _messageTimer.Start();
    }
    private void Chat_LoadingRow(object sender, DataGridRowEventArgs e) => ScheduleMessageRead();
    private void Chat_ScrollChanged(object sender, ScrollChangedEventArgs e) => ScheduleMessageRead();
    private IEnumerable<ChatRow> VisibleRows(DependencyObject parent)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is DataGridRow container)
            {
                if (container.IsVisible && container.Item is ChatRow row)
                {
                    Point position = container.TranslatePoint(new Point(), ChatGrid);
                    if (position.Y < ChatGrid.ActualHeight && position.Y + container.ActualHeight > 0) yield return row;
                }
            }
            else foreach (var row in VisibleRows(child)) yield return row;
        }
    }

    private void RestoreWindow(bool maximize)
    {
        if (maximize) WindowState = WindowState.Maximized;
        else if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
        SetForegroundWindow(new WindowInteropHelper(this).Handle);
        _gridController.CancelSearchNavigation();
        if (maximize)
        {
            SearchBox.Clear();
            // Set keyboard focus after Windows and WPF finish restoring the window's focus.
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (CanFocusWindow) FocusSearch();
            }, DispatcherPriority.Input);
        }
        else FocusSelectedChat();
        if (!_busy && _ready && DateTimeOffset.Now - (_lastAttempt ?? DateTimeOffset.MinValue) > TimeSpan.FromSeconds(30))
            _ = LoadAsync(false);
    }

    private bool CanFocusWindow => !_closed && IsActive && IsVisible && IsEnabled;

    private void FocusSelectedChat()
    {
        if (!CanFocusWindow) return;
        _gridController.CancelSearchNavigation();
        if (!_gridController.FocusSelectedRow()) FocusSearch();
    }

    private void FocusSearch()
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void Query_Changed(object sender, TextChangedEventArgs e) => ScheduleQuery();
    private void Filter_Changed(object sender, SelectionChangedEventArgs e) => ScheduleQuery();
    private void Options_Changed(object sender, RoutedEventArgs e) => ScheduleQuery();
    private void ScheduleQuery()
    {
        if (!_ready) return;
        _gridController.CancelSearchNavigation();
        var superseded = _operation;
        _operation = null; // Search supersession is not a timeout or connection failure.
        superseded?.Cancel();
        _searchTimer.Stop(); _searchTimer.Start();
    }
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await LoadAsync(false);
    private async void More_Click(object sender, RoutedEventArgs e) => await LoadAsync(true);
    private void Tray_Click(object sender, RoutedEventArgs e) => Hide();
    private void Exit_Click(object sender, RoutedEventArgs e) => Quit();
    public void Quit() { _exiting = true; Close(); }
    public void AllowSessionExit() => _exiting = true;
    private void Open_Click(object sender, RoutedEventArgs e) => OpenSelected();
    private void Chat_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        // Header double-click should resize a column, never launch an old selection.
        if (e.ChangedButton == MouseButton.Left && !IsInsideButton(e.OriginalSource as DependencyObject) &&
            ItemsControl.ContainerFromElement(ChatGrid, e.OriginalSource as DependencyObject) is DataGridRow) OpenSelected();
    }
    private void Chat_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not DataGridRow { Item: ChatRow row, ContextMenu: { } menu })
        {
            e.Handled = true;
            return;
        }
        ChatGrid.SelectedItem = row;
        // Capture the requested ID before refresh/sorting can replace or recycle the row.
        menu.Tag = row.Record;
    }
    private void CopyUrl_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not MenuItem { Parent: ContextMenu { Tag: ChatRecord chat } }) return;
        try { Clipboard.SetText(ChatLink.Create(chat).AbsoluteUri); }
        catch (IntegrationException)
        {
            MessageBox.Show(this, "チャットIDの形式が未対応のため、URLをコピーできません。", "URLのコピー", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (ExternalException)
        {
            MessageBox.Show(this, "クリップボードにコピーできませんでした。他のアプリが使用中の可能性があります。少し待ってから、もう一度お試しください。", "URLのコピー", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
    private static bool IsInsideButton(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is ButtonBase) return true;
            source = source is Visual or Visual3D ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return false;
    }
    private void Pin_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // A double-click on the star is a single toggle, never a chat launch.
        if (e.ClickCount > 1) e.Handled = true;
    }
    private void Pin_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Pin_Click(sender, e);
    }
    private void Pin_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { DataContext: ChatRow row }) return;
        var wasPinned = _settings.IsPinned(row.Record);
        _settings.SetPinned(row.Record, !wasPinned);
        if (!_settings.Save())
        {
            _settings.SetPinned(row.Record, wasPinned);
            MessageBox.Show(this, "固定の設定を保存できません。ローカルアプリデータのアクセス権を確認してください。", "固定の保存", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ChatGrid.SelectedItem = row;
        if (row.Record.Source == ChatSource.Codex) _codexSession.KeepVisible(row.Record);
        else if (row.Record.AccountScope == _chatGptScope) _chatGptSession?.KeepVisible(row.Record);
        Render();
        if (ChatGrid.SelectedItem is not null) ChatGrid.ScrollIntoView(ChatGrid.SelectedItem);
    }
    private void OpenSelected()
    {
        if (ChatGrid.SelectedItem is not ChatRow row) return;
        try { _launcher.Open(row.Record); }
        catch (IntegrationException ex) { MessageBox.Show(this, ex.Message, "チャットを開けません", MessageBoxButton.OK, MessageBoxImage.Information); }
    }
    private void Chat_Selected(object sender, SelectionChangedEventArgs e)
    {
        if (_selectedMessage is not null) _selectedMessage.PropertyChanged -= SelectedMessage_Changed;
        var row = ChatGrid.SelectedItem as ChatRow;
        _selectedMessage = row?.Message;
        if (_selectedMessage is not null) _selectedMessage.PropertyChanged += SelectedMessage_Changed;
        UpdateSelectedDetails();
    }
    private void SelectedMessage_Changed(object? sender, PropertyChangedEventArgs e) => UpdateSelectedDetails();
    private void UpdateSelectedDetails()
    {
        var row = ChatGrid.SelectedItem as ChatRow;
        OpenButton.IsEnabled = row is not null;
        OpenButton.Content = row?.Record.Source == ChatSource.ChatGpt ? "ChatGPTで開く (Enter)" : "Codexで開く (Enter)";
        DetailsBox.Text = row is null ? "" : $"{row.Title}\n取得元: {row.SourceLabel}\nプロジェクト: {row.ProjectReference}\nモデル（保存値）: {row.Model}\n思考量（保存値）: {row.ReasoningEffort}\n{row.Location}\n{row.Summary}\n最新メッセージ: {row.Message?.Text ?? "未取得"}\n{row.Message?.Tooltip}\nID: {row.Record.Id}" +
            (row.Record.Source == ChatSource.ChatGpt
                ? "\n既存Codexが保持するChatGPTのキャッシュです。会話本文は取得しません。ブラウザーでは対応するアカウントでログインしてください。"
                : (row.Record.ParentId is null ? "" : $"\n親チャット: {row.Record.ParentId}") + "\nプロジェクト名は保存DBからの参考情報です。説明は保存 preview です。最新メッセージは保存ログの末尾から取得します。");
    }
    private async void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5) { e.Handled = true; await LoadAsync(false); }
        else if (e.Key is Key.F or Key.L && Keyboard.Modifiers == ModifierKeys.Control)
        {
            _gridController.CancelSearchNavigation();
            if (e.Key == Key.F) SearchBox.Clear();
            FocusSearch();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && ChatGrid.IsKeyboardFocusWithin && !IsInsideButton(e.OriginalSource as DependencyObject)) { OpenSelected(); e.Handled = true; }
        else if (e.Key == Key.Escape) { Hide(); e.Handled = true; }
        else if (e.Key is Key.Up or Key.Down && Keyboard.Modifiers == ModifierKeys.None && SearchBox.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            _gridController.RequestSearchNavigation(last: e.Key == Key.Up);
            if (_searchTimer.IsEnabled) await LoadAsync(false);
            else if (!_busy) _gridController.CompleteSearchNavigation(IsActive && IsVisible && SearchBox.IsKeyboardFocusWithin);
        }
        else if (e.Key == Key.Enter && SearchBox.IsKeyboardFocusWithin && !_busy && !_searchTimer.IsEnabled && ChatGrid.Items.Count > 0)
        {
            _gridController.RequestSearchNavigation(last: false);
            _gridController.CompleteSearchNavigation(IsActive && IsVisible && SearchBox.IsKeyboardFocusWithin);
            OpenSelected();
            e.Handled = true;
        }
    }
    private void Usage_Click(object sender, RoutedEventArgs e) => MessageBox.Show(this,
        "タイトル・保存された説明・作業フォルダを検索できます。\n☆: 一覧の上に固定　★: 固定を解除\n固定はSaruCodexだけに保存され、検索・絞り込み条件を守ります。\n\nCtrl+F: 検索キーワードを消して検索欄へ移動\nCtrl+L: 検索欄へ移動して全選択　F5: 一覧を再読み込み\nCtrl+Alt+C: 最前面に最大化し、検索キーワードを消して検索欄へ移動（有効化した場合）\n検索欄で↓ / ↑: 一覧の先頭 / 末尾へ移動（読み込み中は完了後に移動）\n一覧で↓ / ↑: 行を移動　Enter / ダブルクリック: Codexで開く\n× / Esc / 最小化: トレイへ格納\nトレイのクリック: 一覧を表示\nAlt+Tabやトレイから戻ったとき: 選択行へフォーカス（未選択なら先頭）\nファイル → 終了: SaruCodexだけ終了\n\n「すべて」「最近更新」「アーカイブ」で保存履歴を絞り込めます。\nヘルプ → 更新を確認: アプリの新しいバージョンを確認します。",
        "SaruCodexの使い方", MessageBoxButton.OK, MessageBoxImage.Information);
    private void About_Click(object sender, RoutedEventArgs e) => MessageBox.Show(this,
        $"SaruCodex {UpdateWindow.CurrentVersion}\nWindows版Codexの外付けチャット管理アプリ\n\n既存のCodexが会話・実行・認証・承認を担当します。\nSaruCodexは独立した非公式の管理アプリです。",
        "バージョン情報", MessageBoxButton.OK, MessageBoxImage.Information);
    private void Update_Click(object sender, RoutedEventArgs e) => ShowUpdate();
    private void ShowUpdate()
    {
        RestoreWindow();
        if (_updateWindow is not null) { _updateWindow.Activate(); return; }
        _updateWindow = new UpdateWindow(this) { Owner = this };
        try { _updateWindow.ShowDialog(); }
        finally { _updateWindow = null; }
    }
    private void Startup_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || _settingStartup) return;
        try { LoginStartup.SetEnabled(StartupBox.IsChecked == true); _startupEnabled = StartupBox.IsChecked == true; }
        catch (Exception ex)
        {
            _settingStartup = true;
            try { _startupEnabled = LoginStartup.IsEnabled(); }
            catch (Exception) { StartupBox.IsEnabled = false; }
            StartupBox.IsChecked = _startupEnabled;
            _settingStartup = false;
            MessageBox.Show(this, ex is IntegrationException ? ex.Message : "自動起動の設定を変更できませんでした。Windowsのユーザー権限を確認してください。", "自動起動", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
    private void Preferences_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _settings.AutoRefresh = AutoBox.IsChecked == true;
        _settings.GlobalShortcut = HotkeyBox.IsChecked == true;
        SetHotkey();
        SaveSettings();
    }
    private async void Folder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Codexの保存履歴フォルダを選択（読み取り専用）", InitialDirectory = _settings.CodexHome };
        if (dialog.ShowDialog(this) != true) return;
        _settings.HistoryDirectory = dialog.FolderName;
        _operation?.Cancel();
        _codexSession = new HistorySourceSession(new SqliteHistoryProvider(_settings.CodexHome));
        _messagePreviews.Dispose();
        _messagePreviews = new MessagePreviewController(new RolloutMessageProvider(_settings.CodexHome));
        _chatGptSession = null; _chatGptScope = null; _chatGptDiscoveryError = null;
        _settings.ChatGptAccountScope = null;
        SaveSettings();
        await LoadAsync(false);
    }
    private void SaveSettings()
    {
        if (!_settings.Save()) MessageBox.Show(this, "SaruCodexの設定を保存できません。ローカルアプリデータのアクセス権を確認してください。", "設定の保存", MessageBoxButton.OK, MessageBoxImage.Information);
    }
    private void SetHotkey()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        if (_hotkeyRegistered) { UnregisterHotKey(handle, 1); _hotkeyRegistered = false; }
        if (HotkeyBox.IsChecked == true)
        {
            _hotkeyRegistered = RegisterHotKey(handle, 1, 0x0001 | 0x0002 | 0x4000, 0x43);
            if (!_hotkeyRegistered)
            {
                _settings.GlobalShortcut = false;
                HotkeyBox.IsChecked = false;
                MessageBox.Show(this, "Ctrl + Alt + C は登録できませんでした。他のアプリで使用中の可能性があります。", "ショートカット", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
    }
    private IntPtr WindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x0312 && wParam.ToInt32() == 1) { RestoreWindow(maximize: true); handled = true; }
        return IntPtr.Zero;
    }
    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting) { e.Cancel = true; Hide(); return; }
        _closed = true;
        _operation?.Cancel();
        _refreshTimer.Stop(); _searchTimer.Stop(); _expiryTimer.Stop(); _messageTimer.Stop();
        _messagePreviews.Dispose();
        if (WindowState == WindowState.Normal) { _settings.Width = Width; _settings.Height = Height; }
        _settings.ColumnWidthsById = _gridController.CaptureColumnWidths();
        _settings.ColumnWidths = null;
        _settings.Save();
        if (_hotkeyRegistered) UnregisterHotKey(new WindowInteropHelper(this).Handle, 1);
        _hwndSource?.RemoveHook(WindowProc);
        _tray.Visible = false; _tray.Icon?.Dispose(); _tray.Dispose();
        base.OnClosing(e);
    }

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint virtualKey);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
}

public sealed record ChatRow(ChatRecord Record, bool Stale, bool IsPinned = false, MessagePreviewCell? Message = null,
    bool UpdatedWithinHour = false)
{
    public string PinSymbol => IsPinned ? "★" : "☆";
    public string PinAction => IsPinned ? "上部固定を解除" : "上に固定";
    public string Title => Record.Title;
    public string SourceLabel => (Record.Source == ChatSource.ChatGpt ? "ChatGPT" : "Codex") + (Stale ? "（前回）" : "");
    public string Model => Record.Source == ChatSource.Codex && !string.IsNullOrWhiteSpace(Record.Model)
        ? Record.Model : "未取得";
    public string ModelTooltip => Record.Source == ChatSource.ChatGpt ? "ChatGPT Webのモデル名は取得していません。"
        : string.IsNullOrWhiteSpace(Record.Model)
        ? "保存DBからモデル名を取得できません。値がない場合や未対応の保存形式を含みます。"
        : $"{Record.Model}\n保存DBに記録されたモデル名です。現在実行中のモデルを保証しません。" + (Stale ? "\n前回取得した値を表示しています。" : "");
    public string ReasoningEffort => Record.Source == ChatSource.Codex && !string.IsNullOrWhiteSpace(Record.ReasoningEffort)
        ? Record.ReasoningEffort : "未取得";
    public string ReasoningEffortTooltip => Record.Source == ChatSource.ChatGpt ? "ChatGPT Webの思考量は取得していません。"
        : string.IsNullOrWhiteSpace(Record.ReasoningEffort)
        ? "保存DBから思考量を取得できません。値がない場合や未対応の保存形式を含みます。"
        : $"{Record.ReasoningEffort}\n保存DBに記録された思考量の設定値です。現在実行中の設定を保証しません。" + (Stale ? "\n前回取得した値を表示しています。" : "");
    public string Status => Stale ? "? 取得失敗・不明" : RuntimeStates.Label(Record.State);
    public string ProjectReference => Record.Source == ChatSource.ChatGpt ? "ChatGPT Web" : Record.ProjectReferenceName ?? "未取得";
    public string ProjectReferenceTooltip => Record.Source == ChatSource.ChatGpt ? "ChatGPT Webから取得したチャットです。個別のプロジェクト名は取得していません。"
        : Record.ProjectReferenceName is null
        ? "保存DBから一意に完全一致するプロジェクト名を取得できません。未一致・複数候補・未対応の保存形式を含みます。"
        : $"{Record.ProjectReferenceName}\n保存DBのルートフォルダと作業フォルダの完全一致による参考情報です。現在の所属を保証しません。";
    public string Location => Record.Source == ChatSource.ChatGpt ? "—" : Record.WorkingDirectory;
    public string Summary
    {
        get
        {
            var text = System.Text.RegularExpressions.Regex.Replace(Record.Summary, @"\s+", " ").Trim();
            return text.Length <= 180 ? text : text[..180] + "…";
        }
    }
    public string Updated => Record.UpdatedAt.ToLocalTime().ToString("yyyy/MM/dd HH:mm");
    public string Kind => Record.IsSubagent ? "補助エージェント" : "チャット";
    // WPF accessibility uses ToString for row names. Never expose a record dump or full preview there.
    public override string ToString() => Title;
}
