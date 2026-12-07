namespace SaruCodex.Core.History;

/// <summary>
/// Owns one provider/account's paged history. Independent instances isolate source failures.
/// Call from the UI context when getPinnedIds reads UI-owned settings; awaits retain that context.
/// </summary>
public sealed class HistorySourceSession
{
    public const int MaxPages = 500;
    private readonly IHistoryProvider _provider;
    private readonly object _gate = new();
    private ChatRecord[] _history = [], _pins = [];
    private readonly List<ChatRecord> _keptDuringLoad = [];
    private Func<IReadOnlyCollection<string>> _getPinnedIds = () => Array.Empty<string>();
    private HistoryQuery? _query;
    private HashSet<string> _cursors = new(StringComparer.Ordinal);
    private CancellationTokenSource? _active;
    private long _generation;
    private bool _loading;
    private int _pages;
    private string? _nextCursor, _error;
    private DateTimeOffset? _fetchedAt;
    private string _sourceDescription = "";

    public HistorySourceSession(IHistoryProvider provider) => _provider = provider ?? throw new ArgumentNullException(nameof(provider));

    public IReadOnlyList<ChatRecord> Chats
    {
        get
        {
            ChatRecord[] history, pins;
            Func<IReadOnlyCollection<string>> getPins;
            lock (_gate) { history = _history; pins = _pins; getPins = _getPinnedIds; }
            HashSet<string> selected;
            try { selected = CapturePins(getPins); }
            catch { selected = new(StringComparer.Ordinal); }
            // Saved pin rows are filtered against the latest selection even between refreshes.
            return pins.Where(chat => selected.Contains(chat.Id)).Concat(history)
                .DistinctBy(chat => chat.Key, StringComparer.Ordinal).ToArray();
        }
    }
    public string? NextCursor { get { lock (_gate) return _nextCursor; } }
    public DateTimeOffset? FetchedAt { get { lock (_gate) return _fetchedAt; } }
    public string SourceDescription { get { lock (_gate) return _sourceDescription; } }
    public string? Error { get { lock (_gate) return _error; } }
    public bool CanReadMore { get { lock (_gate) return !_loading && _error is null && _nextCursor is not null; } }

    public async Task LoadAsync(HistoryQuery query, bool more, Func<IReadOnlyCollection<string>> getPinnedIds, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(getPinnedIds);
        var normalized = query with { Search = query.Search.Trim(), Cursor = null, ThreadIds = query.ThreadIds?.ToArray() };
        CancellationTokenSource? previous;
        var operation = CancellationTokenSource.CreateLinkedTokenSource(token);
        long generation;
        ChatRecord[] priorHistory;
        HashSet<string> cursors;
        int pages, targetCount;
        string? cursor;
        bool append;
        lock (_gate)
        {
            bool sameQuery = SameQuery(_query, normalized);
            if (more && sameQuery && (_loading || _error is not null || _nextCursor is null)) { operation.Dispose(); return; }
            previous = _active;
            _active = operation;
            generation = ++_generation;
            _getPinnedIds = getPinnedIds;
            if (!sameQuery)
            {
                _history = []; _pins = []; _cursors.Clear(); _pages = 0;
                _nextCursor = null; _fetchedAt = null; _sourceDescription = ""; _error = null;
            }
            _query = normalized;
            priorHistory = _history;
            append = more && sameQuery;
            cursor = append ? _nextCursor : null;
            cursors = append ? new HashSet<string>(_cursors, StringComparer.Ordinal) : new(StringComparer.Ordinal);
            pages = append ? _pages : 0;
            targetCount = !append && sameQuery ? _history.Length : 0;
            _keptDuringLoad.Clear();
            _loading = true;
        }
        // Superseded providers may ignore cancellation; WaitAsync plus generation still prevents stale writes.
        try { previous?.Cancel(); }
        catch (ObjectDisposedException) { }
        catch (AggregateException) { /* A provider's cancellation callback cannot prevent the new generation from loading. */ }
        try
        {
            var fetched = new Dictionary<string, ChatRecord>(StringComparer.Ordinal);
            HistoryPage page;
            do
            {
                operation.Token.ThrowIfCancellationRequested();
                if (++pages > MaxPages) throw new SessionReadException("履歴のページ数が上限を超えました。検索条件を絞って再読み込みしてください。");
                page = await _provider.ReadPageAsync(normalized with { Cursor = cursor }, operation.Token).WaitAsync(operation.Token);
                operation.Token.ThrowIfCancellationRequested();
                foreach (var chat in page.Chats)
                    if (!string.IsNullOrWhiteSpace(chat.Id)) fetched[chat.Key] = chat;
                cursor = page.NextCursor;
                if (cursor is not null && (string.IsNullOrWhiteSpace(cursor) || !cursors.Add(cursor)))
                    throw new SessionReadException("履歴のページ情報が繰り返されたか無効です。再読み込みしてください。");
                if (cursor is not null && pages >= MaxPages)
                    throw new SessionReadException("履歴のページ数が上限を超えました。検索条件を絞って再読み込みしてください。");
            } while (!append && cursor is not null && fetched.Count < targetCount);

            var pinned = await PinnedHistoryReader.ReadAsync(_provider, normalized, getPinnedIds, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            var updatedHistory = Merge((append ? priorHistory : Array.Empty<ChatRecord>()).Concat(fetched.Values));
            var updatedPins = Merge(pinned);
            lock (_gate)
            {
                if (generation != _generation) return;
                operation.Token.ThrowIfCancellationRequested();
                _history = Merge(_keptDuringLoad.Concat(updatedHistory));
                _pins = updatedPins;
                _cursors = cursors; _pages = pages; _nextCursor = cursor;
                _sourceDescription = page.SourceDescription;
                _fetchedAt = DateTimeOffset.Now;
                _error = null;
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (generation != _generation) return;
                _error = ex switch
                {
                    OperationCanceledException => "履歴の取得が中止されたかタイムアウトしました。前回取得分がある場合は古い情報として表示しています。",
                    SessionReadException => ex.Message,
                    IntegrationException => ex.Message, // Providers use this type only for safe, user-facing diagnostics.
                    _ => "履歴を取得できません。接続先・保存先・データ形式を確認して再読み込みしてください。前回取得分は最新とは限りません。"
                };
                _nextCursor = null;
            }
        }
        finally
        {
            lock (_gate)
                if (generation == _generation) { _loading = false; _active = null; _keptDuringLoad.Clear(); }
            operation.Dispose();
        }
    }

    public void KeepVisible(ChatRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (string.IsNullOrWhiteSpace(record.Id)) return;
        lock (_gate)
        {
            _history = Merge(_history.Append(record));
            if (_loading) _keptDuringLoad.Add(record);
        }
    }

    private static ChatRecord[] Merge(IEnumerable<ChatRecord> chats)
    {
        var unique = new Dictionary<string, ChatRecord>(StringComparer.Ordinal);
        foreach (var chat in chats)
            if (!string.IsNullOrWhiteSpace(chat.Id)) unique[chat.Key] = chat;
        return unique.Values.ToArray();
    }
    private static bool SameQuery(HistoryQuery? left, HistoryQuery right) => left is not null
        && left.Search == right.Search && left.Archive == right.Archive && left.IncludeSubagents == right.IncludeSubagents
        && left.PageSize == right.PageSize
        && (left.ThreadIds is null ? right.ThreadIds is null : right.ThreadIds is not null && left.ThreadIds.SequenceEqual(right.ThreadIds, StringComparer.Ordinal));
    private static HashSet<string> CapturePins(Func<IReadOnlyCollection<string>> getPins) => getPins()
        .Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).ToHashSet(StringComparer.Ordinal);
    private sealed class SessionReadException(string message) : Exception(message);
}
