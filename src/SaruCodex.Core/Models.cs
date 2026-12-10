namespace SaruCodex.Core;

public enum RuntimeState { Unknown, Active, Idle, NotLoaded, WaitingForInput, WaitingForApproval, Error }
public enum ConnectionState { Live, HistoryOnly, Unavailable, Incompatible, TimedOut }
public enum ArchiveFilter { Current, Archived, All }
public enum ViewFilter { All, Active, NeedsAttention, Recent, Archived }
public enum ChatSource { Codex, ChatGpt }

public sealed record ChatRecord(
    string Id, string Title, string WorkingDirectory, string Summary,
    DateTimeOffset UpdatedAt, bool Archived, bool IsSubagent,
    string? ParentId = null, string? Project = null,
    RuntimeState State = RuntimeState.Unknown, DateTimeOffset? StateObservedAt = null,
    string? Host = null, string? ProjectReferenceName = null,
    ChatSource Source = ChatSource.Codex, string? AccountScope = null, string? RolloutPath = null,
    string? ReasoningEffort = null, string? Model = null)
{
    public string Key => ChatIdentity.Prefix(Source, AccountScope) + Id;
}

public static class ChatIdentity
{
    public static string Prefix(ChatSource source, string? accountScope = null) => source switch
    {
        ChatSource.Codex => "codex:",
        ChatSource.ChatGpt when !string.IsNullOrWhiteSpace(accountScope) =>
            "chatgpt:" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(accountScope)) + ":",
        _ => throw new IntegrationException("チャットの取得元またはアカウントを確認できません。")
    };
}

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
    void Open(ChatRecord chat);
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
                byId[chat.Key] = chat with { State = RuntimeState.Unknown, StateObservedAt = null, Project = null };
        if (IsFresh(live, now, maxAge))
            foreach (var chat in live.Chats)
            {
                if (string.IsNullOrWhiteSpace(chat.Id)) continue;
                if (byId.TryGetValue(chat.Key, out var old))
                    byId[chat.Key] = old with { Title = chat.Title, Summary = chat.Summary,
                        Project = chat.Project, State = chat.State, StateObservedAt = live.CheckedAt, Host = chat.Host };
                else byId[chat.Key] = chat with { StateObservedAt = live.CheckedAt };
            }
        return byId.Values.OrderByDescending(c => c.UpdatedAt).ThenBy(c => c.Key, StringComparer.Ordinal).ToArray();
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
    public static Uri Create(ChatRecord chat)
    {
        var codex = Create(chat.Id); // Share the strict technical ID validation.
        return chat.Source switch
        {
            ChatSource.Codex => codex,
            ChatSource.ChatGpt when !string.IsNullOrWhiteSpace(chat.AccountScope) => new Uri("https://chatgpt.com/c/" + Uri.EscapeDataString(chat.Id)),
            _ => throw new IntegrationException("チャットの取得元を確認できないため、URLを作成できません。")
        };
    }
    public static Uri Create(string id)
    {
        if (!Guid.TryParseExact(id, "D", out _))
            throw new IntegrationException("チャットIDの形式が未対応です。URLを開けません。");
        return new Uri("codex://threads/" + Uri.EscapeDataString(id));
    }
}

public enum MessagePreviewState { Available, NoMessage, Unavailable, Unsupported }
public sealed record MessagePreview(MessagePreviewState State, string Text = "", DateTimeOffset? Timestamp = null,
    string? Phase = null, string? Role = null);
public interface IMessagePreviewProvider
{
    Task<MessagePreview> ReadAsync(ChatRecord chat, CancellationToken cancellationToken);
}
