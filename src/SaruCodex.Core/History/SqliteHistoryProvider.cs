using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SaruCodex.Core.History;

public sealed class SqliteHistoryProvider(string codexHome) : IHistoryProvider
{
    private sealed record PageCursor(int Version, string Database, string Query, long Updated, string Id);
    private sealed record Schema(HashSet<string> Columns, bool SpawnEdges);

    public Task<HistoryPage> ReadPageAsync(HistoryQuery query, CancellationToken cancellationToken)
        => Task.Run(() => ReadPage(query, cancellationToken), cancellationToken);

    private HistoryPage ReadPage(HistoryQuery query, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (query.PageSize is < 1 or > 500)
            throw new IntegrationException("1ページの件数は1〜500件で指定してください。");
        if (!Enum.IsDefined(query.Archive)) throw new IntegrationException("履歴フィルターが未対応です。");
        query = query with { ThreadIds = NormalizeThreadIds(query.ThreadIds, token) };
        string signature = QuerySignature(query);
        PageCursor? cursor = DecodeCursor(query.Cursor, signature);
        var candidates = DiscoverDatabases(token);
        if (candidates.Count == 0)
            throw new IntegrationException("Codexの保存履歴が見つかりません。設定でCodexのデータ保存先を確認してください。");

        bool readable = false;
        foreach (string path in candidates)
        {
            token.ThrowIfCancellationRequested();
            // If a newer supported database appears between pages, require a refresh, never mix snapshots.
            try
            {
                using var database = new NativeSqlite(path);
                readable = true;
                var schema = InspectSchema(database, token);
                if (schema is null) continue;
                if (cursor is not null && cursor.Database != Path.GetFileName(path))
                    throw new IntegrationException("保存履歴のバージョンが変わりました。一覧を更新してください。");
                return QueryPage(database, path, schema, query, cursor, signature, path != candidates[0], token);
            }
            catch (IntegrationException) when (!readable && path != candidates[^1])
            {
                // A stale higher-version file may no longer be readable; check the next candidate.
            }
        }
        throw new IntegrationException("現在のCodexの保存履歴形式には対応していません。SaruCodexの更新が必要です。");
    }

    private List<string> DiscoverDatabases(CancellationToken token)
    {
        try
        {
            if (!Directory.Exists(codexHome)) return [];
            return Directory.EnumerateFiles(codexHome, "state_*.sqlite", SearchOption.TopDirectoryOnly)
                .Select(path => new { Path = path, Version = DatabaseVersion(path) })
                .Where(candidate => candidate.Version >= 0)
                .OrderByDescending(candidate => candidate.Version)
                .Select(candidate => { token.ThrowIfCancellationRequested(); return candidate.Path; }).ToList();
        }
        catch (UnauthorizedAccessException) { throw new IntegrationException("Codexの保存先を読み取る権限がありません。"); }
        catch (IOException) { throw new IntegrationException("Codexの保存先にアクセスできません。設定したフォルダーを確認してください。"); }
    }

    private static int DatabaseVersion(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        return name.StartsWith("state_", StringComparison.Ordinal)
            && int.TryParse(name.AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out int version) ? version : -1;
    }

    private static Schema? InspectSchema(NativeSqlite database, CancellationToken token)
    {
        var columns = database.Query("PRAGMA table_info(threads)", [], token)
            .Select(row => row[1] ?? "").ToHashSet(StringComparer.Ordinal);
        if (!new[] { "id", "title", "cwd", "source", "archived" }.All(columns.Contains)
            || (!columns.Contains("updated_at") && !columns.Contains("updated_at_ms"))) return null;
        var edgeColumns = database.Query("PRAGMA table_info(thread_spawn_edges)", [], token)
            .Select(row => row[1]).ToHashSet(StringComparer.Ordinal);
        return new Schema(columns, edgeColumns.Contains("child_thread_id") && edgeColumns.Contains("parent_thread_id"));
    }

    private static HistoryPage QueryPage(NativeSqlite database, string path, Schema schema, HistoryQuery query,
        PageCursor? cursor, string signature, bool usingOlderDatabase, CancellationToken token)
    {
        var columns = schema.Columns;
        string Optional(string name) => columns.Contains(name) ? "t." + name : "NULL";
        string title = columns.Contains("name") ? "COALESCE(NULLIF(t.name,''),t.title)" : "t.title";
        string preview = columns.Contains("preview") ? "COALESCE(t.preview,'')" : "''";
        string reasoningEffort = columns.Contains("reasoning_effort")
            ? "CASE WHEN typeof(t.reasoning_effort) = 'text' THEN t.reasoning_effort END" : "NULL";
        string model = columns.Contains("model")
            ? "CASE WHEN typeof(t.model) = 'text' THEN t.model END" : "NULL";
        string seconds = columns.Contains("updated_at") ? "t.updated_at * 1000" : "0";
        string updated = columns.Contains("updated_at_ms") ? $"COALESCE(t.updated_at_ms,{seconds},0)" : $"COALESCE({seconds},0)";
        string parent = schema.SpawnEdges ? "e.parent_thread_id" : "NULL";
        string edgeJoin = schema.SpawnEdges ? " LEFT JOIN thread_spawn_edges e ON e.child_thread_id = t.id" : "";
        var clauses = new List<string> { "t.id IS NOT NULL", "t.id <> ''" };
        var parameters = new List<object?>();
        if (query.ThreadIds is not null)
        {
            clauses.Add(query.ThreadIds.Count == 0 ? "0" : "t.id IN (" + string.Join(',', Enumerable.Repeat("?", query.ThreadIds.Count)) + ")");
            parameters.AddRange(query.ThreadIds);
        }
        if (query.Archive != ArchiveFilter.All)
        {
            clauses.Add("t.archived = ?");
            parameters.Add(query.Archive == ArchiveFilter.Archived ? 1 : 0);
        }
        if (!query.IncludeSubagents)
        {
            clauses.Add("COALESCE(t.source,'') NOT LIKE '%\"subagent\"%'");
            if (columns.Contains("thread_source"))
                clauses.Add("COALESCE(t.thread_source,'') NOT IN ('subagent','guardian_review')");
            if (columns.Contains("agent_path"))
                clauses.Add("(t.agent_path IS NULL OR t.agent_path = '' OR t.agent_path = '/root')");
            if (schema.SpawnEdges) clauses.Add("e.child_thread_id IS NULL");
        }
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            clauses.Add($"({title} LIKE ? ESCAPE '\\' OR {preview} LIKE ? ESCAPE '\\' OR t.cwd LIKE ? ESCAPE '\\')");
            string search = "%" + query.Search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            parameters.AddRange([search, search, search]);
        }
        if (cursor is not null)
        {
            clauses.Add($"({updated} < ? OR ({updated} = ? AND t.id < ?))");
            parameters.AddRange([cursor.Updated, cursor.Updated, cursor.Id]);
        }
        parameters.Add(query.PageSize + 1);
        string sql = $"SELECT t.id,{title},t.cwd,{preview},{updated},t.archived,t.source,{Optional("thread_source")},{Optional("agent_path")},{parent},{Optional("attached_thread_parent_id")},{Optional("rollout_path")},{reasoningEffort},{model} "
            + $"FROM threads t{edgeJoin} WHERE {string.Join(" AND ", clauses)} ORDER BY {updated} DESC,t.id DESC LIMIT ?";
        var rows = database.Query(sql, parameters, token);
        var projectReferences = SavedProjectLookup.Read(database, token);
        bool more = rows.Count > query.PageSize;
        var pageRows = rows.Take(query.PageSize).ToArray();
        var chats = pageRows.Select(ToRecord)
            .Select(chat => chat with { ProjectReferenceName = projectReferences.FindName(chat.WorkingDirectory) })
            .DistinctBy(chat => chat.Id, StringComparer.Ordinal).ToArray();
        string? next = null;
        if (more && pageRows.Length > 0)
        {
            var last = pageRows[^1];
            next = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new PageCursor(1, Path.GetFileName(path), signature, ParseTimestamp(last[4]), last[0]!)));
        }
        return new HistoryPage(chats, next, "保存履歴（読み取り専用）: " + Path.GetFileName(path)
            + (usingOlderDatabase ? "（新しい形式は未対応のため旧DBを使用。最新とは限りません）" : ""));
    }

    private static ChatRecord ToRecord(string?[] row)
    {
        bool subagent = row[7] is "subagent" or "guardian_review"
            || (!string.IsNullOrEmpty(row[8]) && row[8] != "/root") || !string.IsNullOrEmpty(row[9]);
        string? parent = row[9] ?? row[10];
        if (!string.IsNullOrWhiteSpace(row[6]) && row[6]!.TrimStart().StartsWith('{'))
        {
            try
            {
                using var source = JsonDocument.Parse(row[6]!);
                if (source.RootElement.TryGetProperty("subagent", out var agent))
                {
                    subagent = true;
                    if (parent is null && agent.ValueKind == JsonValueKind.Object
                        && agent.TryGetProperty("thread_spawn", out var spawn) && spawn.ValueKind == JsonValueKind.Object
                        && spawn.TryGetProperty("parent_thread_id", out var parentId) && parentId.ValueKind == JsonValueKind.String)
                        parent = parentId.GetString();
                }
            }
            catch (JsonException) { /* Unknown source metadata must not crash the entire history list. */ }
        }
        DateTimeOffset updated;
        try { updated = DateTimeOffset.FromUnixTimeMilliseconds(ParseTimestamp(row[4])); }
        catch (ArgumentOutOfRangeException) { throw new IntegrationException("保存履歴の更新日時形式が未対応です。"); }
        return new ChatRecord(row[0]!, row[1] ?? "", row[2] ?? "", row[3] ?? "", updated,
            row[5] == "1", subagent, parent, RolloutPath: row[11],
            ReasoningEffort: string.IsNullOrWhiteSpace(row[12]) ? null : row[12]!.Trim(),
            Model: string.IsNullOrWhiteSpace(row[13]) ? null : row[13]!.Trim());
    }

    private static long ParseTimestamp(string? value) => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed)
        ? parsed : throw new IntegrationException("保存履歴の更新日時形式が未対応です。");

    private static IReadOnlyList<string>? NormalizeThreadIds(IReadOnlyList<string>? ids, CancellationToken token)
    {
        if (ids is null) return null;
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? value in ids)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(value)) continue;
            string id = value.Trim();
            // SQLite's native UTF-8 string binding cannot represent an embedded terminator safely.
            if (id.Contains('\0')) throw new IntegrationException("チャットIDの形式が不正です。");
            unique.Add(id);
            if (unique.Count > 500) throw new IntegrationException("1回の履歴取得で指定できるチャットIDは500件までです。");
        }
        return unique.Order(StringComparer.Ordinal).ToArray();
    }

    private static string QuerySignature(HistoryQuery query) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new { Search = query.Search.Trim(), query.Archive, query.IncludeSubagents, query.ThreadIds })));

    private static PageCursor? DecodeCursor(string? encoded, string signature)
    {
        if (encoded is null) return null;
        try
        {
            if (encoded.Length > 8192) throw new FormatException();
            var cursor = JsonSerializer.Deserialize<PageCursor>(Convert.FromBase64String(encoded));
            if (cursor is null || cursor.Version != 1 || cursor.Query != signature || string.IsNullOrEmpty(cursor.Id)
                || string.IsNullOrEmpty(cursor.Database)) throw new FormatException();
            return cursor;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException)
        { throw new IntegrationException("ページ情報が無効です。一覧を更新してください。"); }
    }
}
