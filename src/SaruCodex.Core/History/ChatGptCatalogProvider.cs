using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SaruCodex.Core.History;

public sealed record ChatGptAccount(string HostId, string Label);

/// <summary>Reads only the recent ChatGPT metadata already cached by the existing Codex app.</summary>
public sealed class ChatGptCatalogProvider(string codexHome, string? hostId = null) : IHistoryProvider
{
    private const string Description = "ChatGPT の最近の未アーカイブ一覧キャッシュ（読み取り専用）。全履歴ではありません。クラウドの最新状態との一致は未確認です。";
    private sealed record PageCursor(int Version, string Scope, string Query, double Updated, string Id);
    private sealed record Schema(bool HasProject);

    public Task<HistoryPage> ReadPageAsync(HistoryQuery query, CancellationToken cancellationToken)
        => Task.Run(() => ReadPage(query, cancellationToken), cancellationToken);

    public static Task<IReadOnlyList<ChatGptAccount>> ReadAccountsAsync(string codexHome, CancellationToken token)
        => Task.Run<IReadOnlyList<ChatGptAccount>>(() =>
        {
            token.ThrowIfCancellationRequested();
            using var database = OpenDatabase(codexHome, out _);
            InspectSchema(database, token);
            return ReadAccounts(database, token);
        }, token);

    private HistoryPage ReadPage(HistoryQuery query, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (query.PageSize is < 1 or > 500) throw new IntegrationException("1ページの件数は1〜500件で指定してください。");
        if (!Enum.IsDefined(query.Archive)) throw new IntegrationException("履歴フィルターが未対応です。");
        if (query.Search is null || query.Search.Contains('\0')) throw new IntegrationException("検索文字列の形式が不正です。");
        query = query with { Search = query.Search.Trim(), ThreadIds = NormalizeIds(query.ThreadIds, token) };
        using var database = OpenDatabase(codexHome, out string path);
        var schema = InspectSchema(database, token);
        var accounts = ReadAccounts(database, token);
        string selected = SelectAccount(accounts, hostId);
        string scope = Hash(JsonSerializer.Serialize(new { Path = path.ToUpperInvariant(), Host = selected }));
        string signature = Hash(JsonSerializer.Serialize(new { query.Search, query.Archive, query.IncludeSubagents, query.ThreadIds }));
        var cursor = DecodeCursor(query.Cursor, scope, signature);
        if (query.Archive == ArchiveFilter.Archived)
            return new HistoryPage([], null, Description + " アーカイブ済みチャットはこの保存元から取得できません。");
        if (query.ThreadIds is { Count: 0 }) return new HistoryPage([], null, Description);

        // Use EXISTS rather than a join: duplicate host metadata must not multiply catalog rows.
        var sourceClauses = new List<string> {
            "c.host_id = ? COLLATE BINARY", "c.source_kind = 'chatgpt' COLLATE BINARY", "c.missing_candidate = 0",
            "EXISTS (SELECT 1 FROM local_thread_catalog_hosts h WHERE h.host_id = c.host_id COLLATE BINARY AND h.host_kind = 'chatgpt' COLLATE BINARY)"
        };
        var parameters = new List<object?> { selected };
        if (query.ThreadIds is not null)
        {
            sourceClauses.Add("c.thread_id COLLATE BINARY IN (" + string.Join(',', Enumerable.Repeat("?", query.ThreadIds.Count)) + ")");
            parameters.AddRange(query.ThreadIds);
        }
        // Reject the selected source when an ID/time cannot be represented. In particular a
        // NULL timestamp must not silently disappear behind a later keyset comparison.
        const string invalid = "c.thread_id IS NULL OR length(c.thread_id) <> 36 OR instr(c.thread_id,char(0)) <> 0 "
            + "OR substr(c.thread_id,9,1) <> '-' OR substr(c.thread_id,14,1) <> '-' OR substr(c.thread_id,19,1) <> '-' OR substr(c.thread_id,24,1) <> '-' "
            + "OR length(replace(c.thread_id,'-','')) <> 32 OR replace(c.thread_id,'-','') GLOB '*[^0-9a-fA-F]*' "
            + "OR typeof(c.source_updated_at) NOT IN ('real','integer') OR c.source_updated_at < -62135596800 OR c.source_updated_at >= 253402300800";
        if (database.Query("SELECT 1 FROM local_thread_catalog c WHERE " + string.Join(" AND ", sourceClauses) + " AND (" + invalid + ") LIMIT 1", parameters, token).Count != 0)
            throw new IntegrationException("ChatGPT のチャットIDまたは更新日時の形式が未対応です。不明な値を補って一覧を表示することはできません。");
        string project = schema.HasProject ? "c.project_id" : "NULL";
        // The deployed schema has a host/thread key. Ranking also makes paging deterministic if
        // an otherwise compatible cache has duplicate IDs; only its latest metadata is shown.
        string cte = "WITH ranked AS (SELECT c.thread_id,c.display_title,c.source_updated_at," + project + " AS project_id,"
            + "ROW_NUMBER() OVER (PARTITION BY c.thread_id COLLATE BINARY ORDER BY c.source_updated_at DESC,c.display_title COLLATE BINARY DESC," + project + " DESC) AS rn "
            + "FROM local_thread_catalog c WHERE " + string.Join(" AND ", sourceClauses) + ") ";
        var clauses = new List<string> { "rn = 1" };
        if (query.Search.Length != 0)
        {
            clauses.Add("display_title LIKE ? ESCAPE '\\'");
            parameters.Add("%" + query.Search.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");
        }
        if (cursor is not null)
        {
            clauses.Add("(source_updated_at < ? OR (source_updated_at = ? AND thread_id COLLATE BINARY < ?))");
            parameters.AddRange([cursor.Updated, cursor.Updated, cursor.Id]);
        }
        parameters.Add(query.PageSize + 1);
        // SQLite's default REAL-to-text conversion rounds to 15 digits. The alternate-form-2
        // formatter retains enough digits to round-trip a binary64 key, including fractions.
        string sql = cte + "SELECT thread_id,display_title,printf('%!.17g',source_updated_at),typeof(source_updated_at),project_id "
            + "FROM ranked WHERE " + string.Join(" AND ", clauses)
            + " ORDER BY source_updated_at DESC,thread_id COLLATE BINARY DESC LIMIT ?";
        var rows = database.Query(sql, parameters, token);
        var parsed = rows.Select(row => ParseRow(row, selected)).ToArray();
        var page = parsed.Take(query.PageSize).ToArray();
        string? next = parsed.Length > query.PageSize && page.Length != 0
            ? Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new PageCursor(1, scope, signature, page[^1].Seconds, page[^1].Chat.Id)))
            : null;
        token.ThrowIfCancellationRequested();
        return new HistoryPage(page.Select(item => item.Chat).ToArray(), next, Description);
    }

    private static NativeSqlite OpenDatabase(string home, out string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(home)) throw new ArgumentException();
            path = Path.GetFullPath(Path.Combine(home, "sqlite", "codex.db"));
            if (!File.Exists(path)) throw new IntegrationException("ChatGPT のローカル一覧キャッシュが見つかりません。Codexの保存先と、既存CodexでChatGPTを利用できる状態を確認してください。");
            return new NativeSqlite(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        { throw new IntegrationException("ChatGPT の保存先にアクセスできません。設定したCodexの保存先とアクセス権を確認してください。"); }
    }

    private static Schema InspectSchema(NativeSqlite database, CancellationToken token)
    {
        var columns = database.Query("PRAGMA table_info(local_thread_catalog)", [], token)
            .Select(row => row[1]).ToHashSet(StringComparer.Ordinal);
        var hosts = database.Query("PRAGMA table_info(local_thread_catalog_hosts)", [], token)
            .Select(row => row[1]).ToHashSet(StringComparer.Ordinal);
        if (!new[] { "host_id", "thread_id", "display_title", "source_updated_at", "source_kind", "missing_candidate" }.All(columns.Contains)
            || !hosts.Contains("host_id") || !hosts.Contains("host_kind"))
            throw new IntegrationException("現在のCodexのChatGPT一覧キャッシュ形式には対応していません。SaruCodexの更新が必要です。");
        return new Schema(columns.Contains("project_id"));
    }

    private static IReadOnlyList<ChatGptAccount> ReadAccounts(NativeSqlite database, CancellationToken token)
    {
        var rows = database.Query("SELECT DISTINCT host_id COLLATE BINARY FROM local_thread_catalog_hosts WHERE host_kind = 'chatgpt' COLLATE BINARY ORDER BY host_id COLLATE BINARY", [], token);
        var accounts = new List<ChatGptAccount>();
        foreach (var row in rows)
        {
            string? id = row[0];
            if (string.IsNullOrWhiteSpace(id) || id.Contains('\0')) throw new IntegrationException("ChatGPT のアカウント区分を読み取れません。現在のキャッシュ形式には未対応です。");
            accounts.Add(new ChatGptAccount(id, "キャッシュ " + Hash(id)[..8].ToLowerInvariant()));
        }
        return accounts;
    }

    private static string SelectAccount(IReadOnlyList<ChatGptAccount> accounts, string? requested)
    {
        if (requested is not null)
        {
            if (!accounts.Any(account => account.HostId == requested))
                throw new IntegrationException("選択したChatGPTのキャッシュが見つかりません。アカウントを選び直してください。別のアカウントへは自動で切り替えません。");
            return requested;
        }
        return accounts.Count switch
        {
            1 => accounts[0].HostId,
            0 => throw new IntegrationException("ChatGPT の一覧キャッシュがまだありません。既存CodexでChatGPTを利用できる状態を確認してください。"),
            _ => throw new IntegrationException("ChatGPT のキャッシュが複数あります。表示するアカウント区分を選択してください。")
        };
    }

    private static (ChatRecord Chat, double Seconds) ParseRow(string?[] row, string host)
    {
        if (!IsId(row[0])) throw new IntegrationException("ChatGPT のチャットID形式が未対応です。一覧を更新するかSaruCodexの更新を確認してください。");
        if (row[3] is not ("real" or "integer") || !double.TryParse(row[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds)
            || !double.IsFinite(seconds)) throw InvalidTimestamp();
        DateTimeOffset updated;
        try
        {
            // Decimal multiplication avoids losing the fractional part when converting seconds
            // near today's epoch to 100 ns ticks. The cursor retains the original double value.
            decimal value = decimal.Parse(row[2]!, NumberStyles.Float, CultureInfo.InvariantCulture);
            long ticks = checked((long)decimal.Round(value * TimeSpan.TicksPerSecond));
            updated = DateTimeOffset.UnixEpoch.AddTicks(ticks);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or OverflowException or FormatException)
        { throw InvalidTimestamp(); }
        return (new ChatRecord(row[0]!, row[1] ?? "", "", "", updated, false, false,
            Project: row[4], Host: host, Source: ChatSource.ChatGpt, AccountScope: host), seconds);
    }

    private static IntegrationException InvalidTimestamp() => new("ChatGPT の更新日時形式が未対応です。不明な日時を現在時刻として表示することはできません。");
    private static bool IsId(string? id) => id is { Length: 36 } && Guid.TryParseExact(id, "D", out _);
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static IReadOnlyList<string>? NormalizeIds(IReadOnlyList<string>? ids, CancellationToken token)
    {
        if (ids is null) return null;
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? value in ids)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(value)) continue;
            string id = value.Trim();
            if (id.Contains('\0')) throw new IntegrationException("チャットIDの形式が不正です。");
            unique.Add(id);
            if (unique.Count > 500) throw new IntegrationException("1回の履歴取得で指定できるチャットIDは500件までです。");
        }
        return unique.Order(StringComparer.Ordinal).ToArray();
    }

    private static PageCursor? DecodeCursor(string? encoded, string scope, string signature)
    {
        if (encoded is null) return null;
        try
        {
            if (encoded.Length > 8192) throw new FormatException();
            var cursor = JsonSerializer.Deserialize<PageCursor>(Convert.FromBase64String(encoded));
            if (cursor is null || cursor.Version != 1 || cursor.Scope != scope || cursor.Query != signature
                || !IsId(cursor.Id) || !double.IsFinite(cursor.Updated)) throw new FormatException();
            return cursor;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException)
        { throw new IntegrationException("ChatGPT のページ情報が無効か、検索条件・保存元が変わりました。一覧を更新してください。"); }
    }
}
