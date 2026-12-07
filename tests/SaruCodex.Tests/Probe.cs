using System.Collections;
using System.Diagnostics;
using System.Text.Json;
using SaruCodex.Core;
using SaruCodex.Core.History;
using SaruCodex.Core.Live;
using SaruCodex.Core.Updates;

namespace SaruCodex.Tests;

/// <summary>Explicitly requested, read-only local diagnostic. No titles, summaries, IDs, or environment values are printed.</summary>
internal static class Probe
{
    public static async Task<int> CheckChatGptAsync(string codexHome)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var watch = Stopwatch.StartNew();
        try
        {
            var accounts = await ChatGptCatalogProvider.ReadAccountsAsync(codexHome, deadline.Token);
            if (accounts.Count != 1)
            {
                Console.WriteLine(JsonSerializer.Serialize(new { accountCaches = accounts.Count, needsExplicitSelection = true }));
                return 1;
            }
            var provider = new ChatGptCatalogProvider(codexHome, accounts[0].HostId);
            var records = new List<ChatRecord>(); var cursors = new HashSet<string>(StringComparer.Ordinal);
            string? cursor = null; int pages = 0;
            do
            {
                var page = await provider.ReadPageAsync(new HistoryQuery(PageSize: 37, Cursor: cursor), deadline.Token);
                records.AddRange(page.Chats); cursor = page.NextCursor; pages++;
                if (pages > 100 || (cursor is not null && !cursors.Add(cursor))) throw new IntegrationException("診断のページ上限を超えました。");
            } while (cursor is not null);
            var selected = records.Take(1).Concat(records.TakeLast(1)).Select(chat => chat.Id).ToHashSet(StringComparer.Ordinal);
            var pins = await PinnedHistoryReader.ReadAsync(provider, new(), () => selected, deadline.Token);
            var valid = records.Count > 0 && records.Select(chat => chat.Key).Distinct().Count() == records.Count
                && selected.SetEquals(pins.Select(chat => chat.Id))
                && records.All(chat => chat.Source == ChatSource.ChatGpt && chat.AccountScope == accounts[0].HostId
                    && ChatLink.Create(chat).Host == "chatgpt.com" && chat.State == RuntimeState.Unknown);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                mode = "standalone ChatGPT local cache read; no network or IPC",
                codexEnvironmentPresent = Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(key => key.StartsWith("CODEX_", StringComparison.OrdinalIgnoreCase)),
                accounts = accounts.Count, rows = records.Count, pages, nonemptyTitles = records.Count(chat => !string.IsNullOrWhiteSpace(chat.Title)),
                uniqueSourceAccountKeys = records.Select(chat => chat.Key).Distinct().Count(), exactPinMatch = selected.SetEquals(pins.Select(chat => chat.Id)),
                allRuntimeUnknown = records.All(chat => chat.State == RuntimeState.Unknown), valid, elapsedMilliseconds = watch.ElapsedMilliseconds
            }));
            return valid ? 0 : 1;
        }
        catch (Exception ex) when (ex is IntegrationException or OperationCanceledException)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { errorType = ex.GetType().Name, reason = "ChatGPTキャッシュの独立取得を確認できませんでした。" }));
            return 1;
        }
    }
    public static async Task<int> CheckPinnedHistoryAsync(string codexHome)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var watch = Stopwatch.StartNew();
        try
        {
            var provider = new SqliteHistoryProvider(codexHome);
            var query = new HistoryQuery();
            var recent = await provider.ReadPageAsync(query, deadline.Token);
            var older = recent.NextCursor is null ? null
                : await provider.ReadPageAsync(query with { Cursor = recent.NextCursor }, deadline.Token);
            var selectedIds = recent.Chats.Take(1).Concat(older?.Chats.TakeLast(1) ?? [])
                .Select(chat => chat.Id).ToHashSet(StringComparer.Ordinal);
            var pinned = await PinnedHistoryReader.ReadAsync(provider, query, () => selectedIds, deadline.Token);
            var returnedIds = pinned.Select(chat => chat.Id).ToHashSet(StringComparer.Ordinal);
            var recentIds = recent.Chats.Select(chat => chat.Id).ToHashSet(StringComparer.Ordinal);
            var matches = selectedIds.SetEquals(returnedIds) && pinned.Count == returnedIds.Count;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                mode = "read-only pinned history probe; no saved preference changes",
                codexEnvironmentPresent = Environment.GetEnvironmentVariables().Keys.Cast<string>()
                    .Any(key => key.StartsWith("CODEX_", StringComparison.OrdinalIgnoreCase)),
                firstPageRecords = recent.Chats.Count,
                selectedRecords = selectedIds.Count,
                returnedRecords = pinned.Count,
                exactIdMatch = matches,
                olderThanFirstPageReturned = returnedIds.Count(id => !recentIds.Contains(id)),
                elapsedMilliseconds = watch.ElapsedMilliseconds
            }));
            return matches && selectedIds.Count > 0 ? 0 : 1;
        }
        catch (Exception ex) when (ex is IntegrationException or OperationCanceledException)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { errorType = ex.GetType().Name,
                reason = ex is IntegrationException ? ex.Message : "固定履歴の診断がタイムアウトしました。" }));
            return 1;
        }
    }

    public static async Task<int> CheckMessagesAsync(string codexHome)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var page = await new SqliteHistoryProvider(codexHome).ReadPageAsync(new HistoryQuery(PageSize: 5), deadline.Token);
            var provider = new RolloutMessageProvider(codexHome);
            var results = new List<MessagePreview>();
            foreach (var chat in page.Chats) results.Add(await provider.ReadAsync(chat, deadline.Token));
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                mode = "read-only latest-message probe; no bodies or identifiers in output",
                records = results.Count,
                states = results.GroupBy(item => item.State.ToString()).ToDictionary(group => group.Key, group => group.Count()),
                userMessages = results.Count(item => item.Role == "user"),
                assistantMessages = results.Count(item => item.Role == "assistant"),
                withinTextLimit = results.All(item => item.Text.Length <= 1000),
                codexEnvironmentPresent = Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(key => key.StartsWith("CODEX_", StringComparison.OrdinalIgnoreCase))
            }));
            return results.Count != 0 && results.All(item => item.State == MessagePreviewState.Available) ? 0 : 1;
        }
        catch (Exception)
        {
            Console.WriteLine("{\"result\":\"read-only message probe failed\"}");
            return 1;
        }
    }

    public static async Task<int> CheckUpdatesAsync()
    {
        using var client = new GithubUpdateClient();
        var watch = Stopwatch.StartNew();
        try
        {
            var result = await client.CheckAsync(new Version(0, 1, 0), CancellationToken.None);
            Console.WriteLine(JsonSerializer.Serialize(new { hasPublishedReleases = result.HasPublishedReleases, availableVersion = result.Offer?.Version.ToString(),
                bytes = result.Offer?.Bytes, elapsedMilliseconds = watch.ElapsedMilliseconds }));
            return 0;
        }
        catch (IntegrationException ex)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { errorType = nameof(IntegrationException), reason = ex.Message, elapsedMilliseconds = watch.ElapsedMilliseconds }));
            return 1;
        }
    }

    public static async Task<int> RunAsync(string codexHome)
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            mode = "read-only probe",
            codexEnvironmentPresent = Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(k => k.StartsWith("CODEX_", StringComparison.OrdinalIgnoreCase)),
            threadContextPresent = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CODEX_THREAD_ID")),
            callContextPresent = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CODEX_CALL_ID")),
            turnContextPresent = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CODEX_TURN_ID"))
        }));
        var failed = false;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        foreach (var archive in new[] { ArchiveFilter.Current, ArchiveFilter.Archived })
        {
            var watch = Stopwatch.StartNew();
            try
            {
                var provider = new SqliteHistoryProvider(codexHome);
                var ids = new HashSet<string>(StringComparer.Ordinal);
                var cursors = new HashSet<string>(StringComparer.Ordinal);
                int pages = 0, records = 0, duplicates = 0, subagents = 0, summaries = 0, projectReferences = 0;
                bool allRuntimeUnknown = true; string? cursor = null;
                do
                {
                    var page = await provider.ReadPageAsync(new HistoryQuery(Archive: archive, PageSize: 100, Cursor: cursor), deadline.Token);
                    foreach (var record in page.Chats)
                    {
                        records++;
                        if (!ids.Add(record.Id)) duplicates++;
                        if (record.IsSubagent) subagents++;
                        if (!string.IsNullOrWhiteSpace(record.Summary)) summaries++;
                        if (!string.IsNullOrWhiteSpace(record.ProjectReferenceName)) projectReferences++;
                        allRuntimeUnknown &= record.State == RuntimeState.Unknown && record.StateObservedAt is null;
                    }
                    pages++; cursor = page.NextCursor;
                    if (pages > 1000 || cursor is not null && !cursors.Add(cursor)) throw new IntegrationException("ページ情報が進行しません。");
                } while (cursor is not null);
                Console.WriteLine(JsonSerializer.Serialize(new { archive = archive.ToString(), pages, records, uniqueIds = ids.Count, duplicates,
                    defaultSubagents = subagents, nonemptySummaries = summaries, projectReferences, projectReferencesUnavailable = records - projectReferences,
                    allRuntimeUnknown, elapsedMilliseconds = watch.ElapsedMilliseconds }));
                failed |= subagents != 0 || !allRuntimeUnknown;
            }
            catch (Exception ex) when (ex is IntegrationException or OperationCanceledException)
            {
                failed = true;
                Console.WriteLine(JsonSerializer.Serialize(new { archive = archive.ToString(), errorType = ex.GetType().Name, message = ex is IntegrationException ? ex.Message : "診断がタイムアウトしました。", elapsedMilliseconds = watch.ElapsedMilliseconds }));
            }
        }
        try
        {
            var watch = Stopwatch.StartNew();
            var live = await new DesktopLiveProvider().ReadAsync(deadline.Token);
            Console.WriteLine(JsonSerializer.Serialize(new { liveConnection = live.Connection.ToString(), reason = live.Message, liveRecords = live.Chats.Count, elapsedMilliseconds = watch.ElapsedMilliseconds }));
        }
        catch (OperationCanceledException) { Console.WriteLine("Live probe cancelled by diagnostic deadline."); failed = true; }
        return failed ? 1 : 0;
    }
}
