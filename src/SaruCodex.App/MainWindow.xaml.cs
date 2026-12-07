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
    private IHistoryProvider _history;
    private readonly IChatLauncher _launcher = new WindowsChatLauncher();
    private readonly ChatGridController _gridController;
    private readonly Forms.NotifyIcon _tray;
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(60) };
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer _expiryTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly List<ChatRecord> _historyRows = new();
    private readonly List<ChatRecord> _pinnedRows = new();
    private readonly HashSet<string> _pageCursors = new(StringComparer.Ordinal);
    private CancellationTokenSource? _operation;
    private string? _nextCursor;
    private DateTimeOffset? _historyFetched;
    private string _historySource = "";
    private HistoryQuery? _loadedQuery;
    private string? _historyError;
    private bool _ready, _busy, _closed, _hotkeyRegistered, _exiting, _settingStartup;
    private bool _startupEnabled;
    private HwndSource? _hwndSource;
    private UpdateWindow? _updateWindow;

    public MainWindow()
    {
        _history = new SqliteHistoryProvider(_settings.CodexHome);
        InitializeComponent();
        _gridController = new ChatGridController(ChatGrid, StatusColumn);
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
    private async Task LoadAsync(bool more)
    {
        if (_closed || !_ready || (more && (_busy || _nextCursor is null))) return;
        _searchTimer.Stop();
        _operation?.Cancel();
        var operation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        _operation = operation;
        _busy = true;
        RefreshButton.IsEnabled = false; MoreButton.IsEnabled = false;
        CountLabel.Text = "読み取り中…";
        var query = new HistoryQuery(SearchBox.Text, Filter == ViewFilter.Archived ? ArchiveFilter.Archived : ArchiveFilter.Current,
            SubagentsBox.IsChecked == true, 100, more ? _nextCursor : null);
        try
        {
            var page = await _history.ReadPageAsync(query, operation.Token);
            var fetched = page.Chats.ToList();
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            // Refresh the already browsed range, preserving selection beyond the first page.
            var sameQuery = _loadedQuery is not null && (_loadedQuery with { Cursor = null }) == (query with { Cursor = null });
            var targetCount = !more && sameQuery ? _historyRows.Count : 0;
            while (page.NextCursor is not null && fetched.Count < targetCount)
            {
                if (!cursors.Add(page.NextCursor)) throw new IntegrationException("ページ情報が繰り返されました。一覧を更新してください。");
                page = await _history.ReadPageAsync(query with { Cursor = page.NextCursor }, operation.Token);
                fetched.AddRange(page.Chats);
            }
            // Fetch saved pins independently of the recent page so older pins survive a restart.
            var pinned = await PinnedHistoryReader.ReadAsync(_history, query, () => _settings.PinnedThreadIds, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            if (_operation != operation) return;
            if (!more) { _historyRows.Clear(); _pageCursors.Clear(); }
            var ids = _historyRows.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var chat in fetched)
                if (ids.Add(chat.Id)) _historyRows.Add(chat);
            _pinnedRows.Clear();
            _pinnedRows.AddRange(pinned);
            _loadedQuery = query with { Cursor = null };
            _nextCursor = page.NextCursor;
            _historyError = null;
            if (_nextCursor is not null && !_pageCursors.Add(_nextCursor))
            {
                _nextCursor = null;
                _historyError = "ページ情報が繰り返されました。取得を停止しました。「更新」で再取得してください。";
            }
            _historyFetched = DateTimeOffset.Now;
            _historySource = page.SourceDescription;
        }
        catch (OperationCanceledException)
        {
            if (_operation == operation && !_closed)
            {
                _historyError = "取得がタイムアウトしました。前回の履歴を表示しています。";
            }
        }
        catch (Exception ex)
        {
            if (_operation == operation)
            {
                _historyError = ex is IntegrationException ? ex.Message : "履歴を取得できません。履歴フォルダとアクセス権を確認してください。";
            }
        }
        finally
        {
            if (_operation == operation && !_closed)
            {
                _busy = false;
                RefreshButton.IsEnabled = true;
                Render();
            }
            operation.Dispose();
            if (_operation == operation) _operation = null;
        }
    }

    private void Render()
    {
        if (_closed || !_ready) return;
        var now = DateTimeOffset.Now;
        var loaded = _pinnedRows.Where(c => _settings.PinnedThreadIds.Contains(c.Id))
            .Concat(_historyRows).DistinctBy(c => c.Id, StringComparer.Ordinal).ToArray();
        var rows = loaded
            .Where(c => ChatMerge.Matches(c, SearchBox.Text, Filter, SubagentsBox.IsChecked == true, now))
            .Select(c => new ChatRow(c, _historyError is not null, _settings.PinnedThreadIds.Contains(c.Id))).ToArray();
        _gridController.SetRows(rows);
        HistoryErrorBanner.Visibility = _historyError is null ? Visibility.Collapsed : Visibility.Visible;
        HistoryErrorTitle.Text = _historyFetched is null ? "× 保存履歴を取得できません" : "! 取得失敗 — 表示中の履歴は最新ではありません";
        HistoryErrorDetail.Text = _historyError ?? "";
        FetchedLabel.Text = $"履歴の最終取得: {(_historyFetched?.ToString("yyyy/MM/dd HH:mm:ss") ?? "未取得")}　{_historySource}";
        CountLabel.Text = $"表示 {rows.Length} 件 / この検索で読込 {loaded.Length} 件　{(_nextCursor is null ? "ページ終端" : "次のページあり")}（全チャット件数ではありません）";
        CountLabel.ToolTip = _historySource;
        MoreButton.IsEnabled = !_busy && _nextCursor is not null && _historyError is null;
        EmptyLabel.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyLabel.Text = "該当するチャットがありません。検索条件・履歴フォルダを確認してください。";
    }

    public void RestoreWindow() => RestoreWindow(maximize: false);

    private void RestoreWindow(bool maximize)
    {
        if (maximize) WindowState = WindowState.Maximized;
        else if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
        SetForegroundWindow(new WindowInteropHelper(this).Handle);
        SearchBox.Focus(); SearchBox.SelectAll();
        if (!_busy && _ready && DateTimeOffset.Now - (_historyFetched ?? DateTimeOffset.MinValue) > TimeSpan.FromSeconds(30))
            _ = LoadAsync(false);
    }

    private void Query_Changed(object sender, TextChangedEventArgs e) => ScheduleQuery();
    private void Filter_Changed(object sender, SelectionChangedEventArgs e) => ScheduleQuery();
    private void Options_Changed(object sender, RoutedEventArgs e) => ScheduleQuery();
    private void ScheduleQuery()
    {
        if (!_ready) return;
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
        menu.Tag = row.Record.Id;
    }
    private void CopyUrl_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not MenuItem { Parent: ContextMenu { Tag: string id } }) return;
        try { Clipboard.SetText(ChatLink.Create(id).AbsoluteUri); }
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
        var id = row.Record.Id;
        var wasPinned = _settings.PinnedThreadIds.Contains(id);
        if (wasPinned) _settings.PinnedThreadIds.Remove(id);
        else _settings.PinnedThreadIds.Add(id);
        if (!_settings.Save())
        {
            if (wasPinned) _settings.PinnedThreadIds.Add(id);
            else _settings.PinnedThreadIds.Remove(id);
            MessageBox.Show(this, "固定の設定を保存できません。ローカルアプリデータのアクセス権を確認してください。", "固定の保存", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ChatGrid.SelectedItem = row;
        if (wasPinned)
        {
            _pinnedRows.RemoveAll(c => c.Id == id);
            // Keep an older pin visible immediately after unpinning it.
            if (!_historyRows.Any(c => c.Id == id)) _historyRows.Add(row.Record);
        }
        else if (!_pinnedRows.Any(c => c.Id == id)) _pinnedRows.Add(row.Record);
        Render();
        if (ChatGrid.SelectedItem is not null) ChatGrid.ScrollIntoView(ChatGrid.SelectedItem);
    }
    private void OpenSelected()
    {
        if (ChatGrid.SelectedItem is not ChatRow row) return;
        try { _launcher.Open(row.Record.Id); }
        catch (IntegrationException ex) { MessageBox.Show(this, ex.Message, "Codexで開けません", MessageBoxButton.OK, MessageBoxImage.Information); }
    }
    private void Chat_Selected(object sender, SelectionChangedEventArgs e)
    {
        var row = ChatGrid.SelectedItem as ChatRow;
        OpenButton.IsEnabled = row is not null;
        DetailsBox.Text = row is null ? "" : $"{row.Title}\n{row.Kind}\nプロジェクト: {row.ProjectReference}\n{row.Location}\n{row.Summary}\nID: {row.Record.Id}" +
            (row.Record.ParentId is null ? "" : $"\n親チャット: {row.Record.ParentId}") + "\nプロジェクト名は保存DBからの参考情報です。説明は保存 preview です。会話全履歴は取得しません。";
    }
    private async void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5) { e.Handled = true; await LoadAsync(false); }
        else if (e.Key is Key.F or Key.L && Keyboard.Modifiers == ModifierKeys.Control) { SearchBox.Focus(); SearchBox.SelectAll(); e.Handled = true; }
        else if (e.Key == Key.Enter && ChatGrid.IsKeyboardFocusWithin && !IsInsideButton(e.OriginalSource as DependencyObject)) { OpenSelected(); e.Handled = true; }
        else if (e.Key == Key.Escape) { Hide(); e.Handled = true; }
        else if (e.Key is Key.Down or Key.Enter && SearchBox.IsKeyboardFocusWithin && !_busy && ChatGrid.Items.Count > 0)
        {
            ChatGrid.SelectedIndex = 0;
            ChatGrid.ScrollIntoView(ChatGrid.SelectedItem);
            ChatGrid.Focus();
            if (e.Key == Key.Enter) OpenSelected();
            e.Handled = true;
        }
    }
    private void Usage_Click(object sender, RoutedEventArgs e) => MessageBox.Show(this,
        "タイトル・保存された説明・作業フォルダを検索できます。\n☆: 一覧の上に固定　★: 固定を解除\n固定はSaruCodexだけに保存され、検索・絞り込み条件を守ります。\n\nCtrl+F / Ctrl+L: 検索　F5: 一覧を再読み込み\nCtrl+Alt+C: 最前面に最大化して表示（有効化した場合）\nEnter / ダブルクリック: Codexで開く\n× / Esc / 最小化: トレイへ格納\nトレイのクリック: 一覧を表示\nファイル → 終了: SaruCodexだけ終了\n\n「すべて」「最近更新」「アーカイブ」で保存履歴を絞り込めます。\nヘルプ → 更新を確認: アプリの新しいバージョンを確認します。",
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
        _history = new SqliteHistoryProvider(_settings.CodexHome);
        _historyRows.Clear(); _pinnedRows.Clear(); _nextCursor = null; _historyFetched = null;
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
        _refreshTimer.Stop(); _searchTimer.Stop(); _expiryTimer.Stop();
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

public sealed record ChatRow(ChatRecord Record, bool Stale, bool IsPinned = false)
{
    public string PinSymbol => IsPinned ? "★" : "☆";
    public string PinAction => IsPinned ? "上部固定を解除" : "上に固定";
    public string Title => Record.Title;
    public string Status => Stale ? "? 取得失敗・不明" : RuntimeStates.Label(Record.State);
    public string ProjectReference => Record.ProjectReferenceName ?? "未取得";
    public string ProjectReferenceTooltip => Record.ProjectReferenceName is null
        ? "保存DBから一意に完全一致するプロジェクト名を取得できません。未一致・複数候補・未対応の保存形式を含みます。"
        : $"{Record.ProjectReferenceName}\n保存DBのルートフォルダと作業フォルダの完全一致による参考情報です。現在の所属を保証しません。";
    public string Location => Record.WorkingDirectory;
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
