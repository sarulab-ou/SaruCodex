namespace SaruCodex.Core;

public enum RuntimeState { Unknown, Active, Idle, NotLoaded, WaitingForInput, WaitingForApproval, Error }
public enum ConnectionState { Live, HistoryOnly, Unavailable, Incompatible, TimedOut }
public enum ArchiveFilter { Current, Archived, All }
public enum ViewFilter { All, Active, NeedsAttention, Recent, Archived }

public sealed record ChatRecord(
    string Id, string Title, string WorkingDirectory, string Summary,
    DateTimeOffset UpdatedAt, bool Archived, bool IsSubagent,
    string? ParentId = null, string? Project = null,
    RuntimeState State = RuntimeState.Unknown, DateTimeOffset? StateObservedAt = null,
    string? Host = null, string? ProjectReferenceName = null);

public sealed record HistoryQuery(string Search = "", ArchiveFilter Archive = ArchiveFilter.Current,
    bool IncludeSubagents = false, int PageSize = 100, string? Cursor = null,
    IReadOnlyList<string>? ThreadIds = null);
public sealed record HistoryPage(IReadOnlyList<ChatRecord> Chats, string? NextCursor, string SourceDescription);
public sealed record LiveSnapshot(ConnectionState Connection, IReadOnlyList<ChatRecord> Chats,
    string Message, DateTimeOffset CheckedAt);

public interface IHistoryProvider
{
    Task<HistoryPage> ReadPageAsync(HistoryQuery query, CancellationToken cancellationToken);
}
public interface ILiveProvider
{
    Task<LiveSnapshot> ReadAsync(CancellationToken cancellationToken);
}
public interface IChatLauncher
{
    void Open(string threadId);
}

public sealed class IntegrationException(string message) : Exception(message);

public static class RuntimeStates
{
    // Only explicitly supplied runtime values have meaning. Never infer from timestamps or archive flags.
    public static RuntimeState Parse(string? value) => value switch
    {
        "active" => RuntimeState.Active,
        "idle" => RuntimeState.Idle,
        "notLoaded" => RuntimeState.NotLoaded,
        "waitingForInput" => RuntimeState.WaitingForInput,
        "waitingForApproval" => RuntimeState.WaitingForApproval,
        "error" => RuntimeState.Error,
        _ => RuntimeState.Unknown
    };
    public static string Label(RuntimeState state) => state switch
    {
        RuntimeState.Active => "▶ 実行中",
        RuntimeState.Idle => "○ 応答待機 (idle)",
        RuntimeState.NotLoaded => "◇ 未読込 (notLoaded)",
        RuntimeState.WaitingForInput => "! 入力待ち",
        RuntimeState.WaitingForApproval => "! 承認待ち",
        RuntimeState.Error => "× エラー",
        _ => "? 実行状態不明"
    };
}

public static class ChatMerge
{
    public static bool IsFresh(LiveSnapshot live, DateTimeOffset now, TimeSpan maxAge) =>
        live.Connection == ConnectionState.Live && now - live.CheckedAt <= maxAge && live.CheckedAt <= now.AddSeconds(5);

    public static bool HasFreshRuntime(LiveSnapshot live, DateTimeOffset now, TimeSpan maxAge) =>
        IsFresh(live, now, maxAge) && live.Chats.Any(c => !string.IsNullOrWhiteSpace(c.Id) && c.State != RuntimeState.Unknown);

    public static IReadOnlyList<ChatRecord> Combine(IEnumerable<ChatRecord> history, LiveSnapshot live,
        DateTimeOffset now, TimeSpan maxAge)
    {
        var byId = new Dictionary<string, ChatRecord>(StringComparer.Ordinal);
        foreach (var chat in history)
            if (!string.IsNullOrWhiteSpace(chat.Id))
                byId[chat.Id] = chat with { State = RuntimeState.Unknown, StateObservedAt = null, Project = null };
        if (IsFresh(live, now, maxAge))
            foreach (var chat in live.Chats)
            {
                if (string.IsNullOrWhiteSpace(chat.Id)) continue;
                if (byId.TryGetValue(chat.Id, out var old))
                    byId[chat.Id] = old with { Title = chat.Title, Summary = chat.Summary,
                        Project = chat.Project, State = chat.State, StateObservedAt = live.CheckedAt, Host = chat.Host };
                else byId[chat.Id] = chat with { StateObservedAt = live.CheckedAt };
            }
        return byId.Values.OrderByDescending(c => c.UpdatedAt).ThenBy(c => c.Id, StringComparer.Ordinal).ToArray();
    }

    public static bool Matches(ChatRecord chat, string search, ViewFilter filter, bool subagents, DateTimeOffset now)
    {
        if (chat.IsSubagent && !subagents) return false;
        if (filter == ViewFilter.Archived ? !chat.Archived : chat.Archived) return false;
        if (filter == ViewFilter.Active && chat.State != RuntimeState.Active) return false;
        if (filter == ViewFilter.NeedsAttention && chat.State is not (RuntimeState.WaitingForApproval or RuntimeState.WaitingForInput)) return false;
        if (filter == ViewFilter.Recent && chat.UpdatedAt < now.AddDays(-7)) return false;
        return string.IsNullOrWhiteSpace(search) || new[] { chat.Title, chat.Summary, chat.WorkingDirectory }
            .Any(v => v.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}

public static class ChatLink
{
    public static Uri Create(string id)
    {
        if (!Guid.TryParseExact(id, "D", out _))
            throw new IntegrationException("チャットIDの形式が未対応です。URLを開けません。");
        return new Uri("codex://threads/" + Uri.EscapeDataString(id));
    }
}
