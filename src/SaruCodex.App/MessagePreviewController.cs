using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SaruCodex.Core;

namespace SaruCodex.App;

public sealed class MessagePreviewCell(bool web) : INotifyPropertyChanged
{
    private MessagePreview? _result;
    private bool _loading, _stale;
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Text => web ? "本文未取得" : _stale ? "未取得（履歴取得失敗）" : _result?.State switch
    {
        MessagePreviewState.Available => Role + ": " + Compact(_result.Text),
        MessagePreviewState.NoMessage => "発言なし",
        MessagePreviewState.Unsupported => "未対応・範囲内に発言なし",
        MessagePreviewState.Unavailable => "取得できません",
        _ => _loading ? "読み取り中…" : "未取得"
    };
    private string Role => _result?.Role == "user" ? "ユーザー" : "AI";
    public string Tooltip => web ? "現在のChatGPT一覧キャッシュにはメッセージ本文がありません。"
        : _stale ? "履歴の再取得に失敗したため、最新メッセージとして表示しません。"
        : _result?.State == MessagePreviewState.Available
            ? $"{Role}　{_result.Timestamp?.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss") ?? "日時未取得"}\n{_result.Text}\n\n最後に保存された発言の抜粋です。実行状態・作業完了を示すものではありません。"
            : "表示中の行だけ保存ログの末尾を読み取ります。ログなし・未対応形式・読み取り上限では本文を表示できません。";
    public void SetResult(MessagePreview? result, bool loading = false) { _result = result; _loading = loading; Notify(); }
    public void SetStale(bool stale) { if (_stale == stale) return; _stale = stale; Notify(); }
    private void Notify() { PropertyChanged?.Invoke(this, new(nameof(Text))); PropertyChanged?.Invoke(this, new(nameof(Tooltip))); }
    private static string Compact(string text)
    {
        string value = Regex.Replace(text, @"\s+", " ").Trim();
        if (value.Length <= 240) return value;
        int length = char.IsHighSurrogate(value[239]) ? 239 : 240;
        return value[..length] + "…";
    }
}

/// <summary>UI-context owner: only visible rows are read; results never persist to disk.</summary>
public sealed class MessagePreviewController(IMessagePreviewProvider provider) : IDisposable
{
    private sealed class Entry(ChatRecord chat)
    {
        public ChatRecord Chat { get; } = chat;
        public MessagePreviewCell Cell { get; } = new(chat.Source == ChatSource.ChatGpt);
        public CancellationTokenSource? Pending;
        public bool Complete, Stale;
    }
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(2);
    private bool _disposed;

    public MessagePreviewCell GetCell(ChatRecord chat, bool stale)
    {
        if (!_entries.TryGetValue(chat.Key, out var entry) || entry.Chat.UpdatedAt != chat.UpdatedAt || entry.Chat.RolloutPath != chat.RolloutPath)
        {
            entry?.Pending?.Cancel();
            _entries[chat.Key] = entry = new Entry(chat);
        }
        entry.Stale = stale; entry.Cell.SetStale(stale);
        return entry.Cell;
    }

    public void Invalidate()
    {
        foreach (var entry in _entries.Values)
        {
            entry.Pending?.Cancel(); entry.Pending = null; entry.Complete = false;
            entry.Cell.SetResult(null);
        }
    }

    public void Prune(IEnumerable<string> keys)
    {
        var retained = keys.ToHashSet(StringComparer.Ordinal);
        foreach (string key in _entries.Keys.Where(key => !retained.Contains(key)).ToArray())
        { _entries[key].Pending?.Cancel(); _entries.Remove(key); }
    }

    public Task LoadVisibleAsync(IEnumerable<string> keys)
    {
        if (_disposed) return Task.CompletedTask;
        var visible = keys.ToHashSet(StringComparer.Ordinal);
        foreach (var (key, entry) in _entries)
            if (!visible.Contains(key) && entry.Pending is not null)
            { entry.Pending.Cancel(); entry.Pending = null; entry.Cell.SetResult(null); }
        // Bound cached message bodies even after browsing many pages. Metadata/row state is cheap.
        if (_entries.Values.Count(entry => entry.Complete) > 512)
            foreach (var (key, entry) in _entries)
                if (!visible.Contains(key)) { entry.Complete = false; entry.Cell.SetResult(null); }
        return Task.WhenAll(visible.Where(_entries.ContainsKey).Select(key => ReadAsync(key, _entries[key])));
    }

    private async Task ReadAsync(string key, Entry entry)
    {
        if (entry.Complete || entry.Pending is not null || entry.Stale || entry.Chat.Source != ChatSource.Codex) return;
        using var operation = new CancellationTokenSource();
        entry.Pending = operation; entry.Cell.SetResult(null, loading: true);
        bool entered = false;
        bool Current() => !_disposed && entry.Pending == operation && _entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry);
        try
        {
            await _gate.WaitAsync(operation.Token); entered = true;
            operation.CancelAfter(TimeSpan.FromSeconds(5));
            var result = await provider.ReadAsync(entry.Chat, operation.Token).WaitAsync(operation.Token);
            if (Current()) { entry.Cell.SetResult(result); entry.Complete = true; }
        }
        catch (Exception)
        {
            if (Current()) { entry.Cell.SetResult(new(MessagePreviewState.Unavailable)); entry.Complete = true; }
        }
        finally
        {
            if (entered) _gate.Release();
            if (entry.Pending == operation) entry.Pending = null;
        }
    }

    public void Dispose() { _disposed = true; Invalidate(); _entries.Clear(); }
}
