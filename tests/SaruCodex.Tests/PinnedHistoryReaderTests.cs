using System.Collections.Concurrent;
using SaruCodex.Core;
using SaruCodex.Core.History;

namespace SaruCodex.Tests;

internal static class PinnedHistoryReaderTests
{
    public static void Register(Action<string, Func<Task>> add)
    {
        add("pinned reader skips empty selections and normalizes ID batches while preserving filters", async () =>
        {
            var provider = new DelegateProvider((query, _) => Task.FromResult(Page(query.ThreadIds!.Select(Chat))));
            var empty = await PinnedHistoryReader.ReadAsync(provider, new(), () => ["", " ", "\t"], CancellationToken.None);
            Program.Equal(0, empty.Count); Program.Equal(0, provider.Queries.Count);
            var ids = Enumerable.Range(0, 1001).Select(index => $"id-{index:D4}").Reverse().Concat(["id-0000", " id-0001 ", " "]).ToArray();
            var sourceQuery = new HistoryQuery("search", ArchiveFilter.Archived, true, 1, "ignored-cursor", ["ignored-id"]);
            var chats = await PinnedHistoryReader.ReadAsync(provider, sourceQuery, () => ids, CancellationToken.None);
            Program.Equal(1001, chats.Count); Program.Equal(1001, chats.Select(chat => chat.Id).Distinct().Count());
            Program.Check(provider.Queries.Select(query => query.ThreadIds!.Count).SequenceEqual([500, 500, 1]));
            foreach (var query in provider.Queries)
            {
                Program.Equal("search", query.Search); Program.Equal(ArchiveFilter.Archived, query.Archive);
                Program.Check(query.IncludeSubagents); Program.Equal(500, query.PageSize); Program.Check(query.Cursor is null);
            }
            Program.Check(provider.Queries.SelectMany(query => query.ThreadIds!).SequenceEqual(ids.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).Distinct().Order(StringComparer.Ordinal)));
        });
        add("pinned reader retries a delayed response when another chat is pinned", async () =>
        {
            var firstResponse = new TaskCompletionSource<HistoryPage>(TaskCreationOptions.RunContinuationsAsynchronously);
            string[] pins = ["old"];
            int calls = 0;
            var provider = new DelegateProvider((query, _) => ++calls == 1 ? firstResponse.Task : Task.FromResult(Page(query.ThreadIds!.Select(Chat))));
            var reading = PinnedHistoryReader.ReadAsync(provider, new(), () => pins, CancellationToken.None);
            Program.Equal(1, calls); pins = ["old", "new"];
            firstResponse.SetResult(Page([Chat("old") with { Title = "discard this old response" }]));
            var chats = await reading.WaitAsync(TimeSpan.FromSeconds(3));
            Program.Equal(2, calls); Program.Check(chats.Select(chat => chat.Id).ToHashSet().SetEquals(["old", "new"]));
            Program.Equal("Title old", chats.Single(chat => chat.Id == "old").Title);
        });
        add("pinned reader discards a delayed unpinned chat and stops when none remain", async () =>
        {
            var response = new TaskCompletionSource<HistoryPage>(TaskCreationOptions.RunContinuationsAsynchronously);
            string[] pins = ["removed"];
            var provider = new DelegateProvider((_, _) => response.Task);
            var reading = PinnedHistoryReader.ReadAsync(provider, new(), () => pins, CancellationToken.None);
            pins = [];
            response.SetResult(Page([Chat("removed")]));
            Program.Equal(0, (await reading.WaitAsync(TimeSpan.FromSeconds(3))).Count);
            Program.Equal(1, provider.Queries.Count);
        });
        add("pinned reader discards earlier batches when selection changes during a later batch", async () =>
        {
            var delayed = new TaskCompletionSource<HistoryPage>(TaskCreationOptions.RunContinuationsAsynchronously);
            string[] pins = Enumerable.Range(0, 501).Select(index => $"old-{index:D4}").ToArray();
            var provider = new DelegateProvider((query, _) => query.ThreadIds!.Contains("old-0500")
                ? delayed.Task : Task.FromResult(Page(query.ThreadIds!.Select(Chat))));
            var reading = PinnedHistoryReader.ReadAsync(provider, new(), () => pins, CancellationToken.None);
            Program.Equal(2, provider.Queries.Count); pins = ["replacement"];
            delayed.SetResult(Page([Chat("old-0500")]));
            var chats = await reading.WaitAsync(TimeSpan.FromSeconds(3));
            Program.Equal("replacement", chats.Single().Id); Program.Equal(3, provider.Queries.Count);
        });
        add("pinned reader follows pages and deduplicates only requested IDs", async () =>
        {
            var provider = new DelegateProvider((query, _) => Task.FromResult(query.Cursor is null
                ? Page([Chat("a"), Chat("unrequested")], "second")
                : Page([Chat("a") with { Title = "latest" }, Chat("b")])));
            var result = await PinnedHistoryReader.ReadAsync(provider, new(), () => ["a", "b"], CancellationToken.None);
            Program.Equal(2, result.Count); Program.Equal("latest", result.Single(chat => chat.Id == "a").Title);
            Program.Equal("second", provider.Queries[1].Cursor);
        });
        add("pinned reader rejects repeated cursors and bounds unique-cursor loops", async () =>
        {
            var repeated = new DelegateProvider((_, _) => Task.FromResult(Page([], "same")));
            await Program.Throws<IntegrationException>(() => PinnedHistoryReader.ReadAsync(repeated, new(), () => ["a"], CancellationToken.None));
            Program.Equal(2, repeated.Queries.Count);
            int sequence = 0;
            var endless = new DelegateProvider((_, _) => Task.FromResult(Page([], (++sequence).ToString())));
            await Program.Throws<IntegrationException>(() => PinnedHistoryReader.ReadAsync(endless, new(), () => ["a"], CancellationToken.None));
            Program.Equal(500, endless.Queries.Count);
        });
        add("pinned reader cancellation ends a stalled provider and repeated pin changes", async () =>
        {
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            var untouched = new DelegateProvider((_, _) => Task.FromResult(Page([])));
            await Program.Throws<OperationCanceledException>(() => PinnedHistoryReader.ReadAsync(untouched, new(), () => ["a"], cancelled.Token));
            Program.Equal(0, untouched.Queries.Count);

            using var cancellation = new CancellationTokenSource();
            var stalledResponse = new TaskCompletionSource<HistoryPage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stalled = new DelegateProvider((_, _) => stalledResponse.Task);
            var reading = PinnedHistoryReader.ReadAsync(stalled, new(), () => ["a"], cancellation.Token);
            cancellation.Cancel();
            await Program.Throws<OperationCanceledException>(() => reading.WaitAsync(TimeSpan.FromSeconds(3)));
            stalledResponse.SetResult(Page([]));

            using var changingCancellation = new CancellationTokenSource();
            string[] pins = ["a"]; int calls = 0;
            var changing = new DelegateProvider((query, _) =>
            {
                pins = pins[0] == "a" ? ["b"] : ["a"];
                if (++calls == 3) changingCancellation.Cancel();
                return Task.FromResult(Page(query.ThreadIds!.Select(Chat)));
            });
            await Program.Throws<OperationCanceledException>(() => PinnedHistoryReader.ReadAsync(changing, new(), () => pins, changingCancellation.Token));
            Program.Equal(3, calls);
        });
        add("pinned reader retains the calling UI synchronization context after delayed reads", async () =>
        {
            await Task.Run(() =>
            {
                using var context = new PumpContext();
                var previous = SynchronizationContext.Current;
                SynchronizationContext.SetSynchronizationContext(context);
                try
                {
                    int ownerThread = Environment.CurrentManagedThreadId; int callbacks = 0;
                    var provider = new DelegateProvider((query, _) => Task.Run(async () =>
                    {
                        await Task.Delay(20);
                        return Page(query.ThreadIds!.Select(Chat));
                    }));
                    var reading = PinnedHistoryReader.ReadAsync(provider, new(), () =>
                    {
                        Program.Equal(ownerThread, Environment.CurrentManagedThreadId);
                        Program.Check(ReferenceEquals(context, SynchronizationContext.Current));
                        callbacks++;
                        return new[] { "a" };
                    }, CancellationToken.None);
                    context.RunUntil(reading);
                    Program.Equal("a", reading.GetAwaiter().GetResult().Single().Id);
                    Program.Check(callbacks >= 2);
                }
                finally { SynchronizationContext.SetSynchronizationContext(previous); }
            });
        });
    }

    private static ChatRecord Chat(string id) => new(id, "Title " + id, @"C:\work", "", DateTimeOffset.UnixEpoch, false, false);
    private static HistoryPage Page(IEnumerable<ChatRecord> records, string? cursor = null) => new(records.ToArray(), cursor, "fixture");

    private sealed class DelegateProvider(Func<HistoryQuery, CancellationToken, Task<HistoryPage>> read) : IHistoryProvider
    {
        public List<HistoryQuery> Queries { get; } = [];
        public Task<HistoryPage> ReadPageAsync(HistoryQuery query, CancellationToken cancellationToken)
        {
            Queries.Add(query);
            return read(query, cancellationToken);
        }
    }

    private sealed class PumpContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _work = new();
        public override void Post(SendOrPostCallback callback, object? state) => _work.Add((callback, state));
        public void RunUntil(Task task)
        {
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (!task.IsCompleted)
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("UI context test did not complete.");
                if (_work.TryTake(out var item, 50)) item.Callback(item.State);
            }
        }
        public void Dispose() => _work.Dispose();
    }
}
