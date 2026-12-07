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
