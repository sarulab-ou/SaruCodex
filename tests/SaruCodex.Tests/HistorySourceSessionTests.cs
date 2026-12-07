using SaruCodex.Core;
using SaruCodex.Core.History;

namespace SaruCodex.Tests;

internal static class HistorySourceSessionTests
{
    public static void Register(Action<string, Func<Task>> add)
    {
        add("source session deduplicates page rows by key and records successful fetch metadata", async () =>
        {
            var provider = new Provider((_, _) => Task.FromResult(Page([Chat("a"), Chat("a", "latest"), Chat("b")], "next")));
            var session = new HistorySourceSession(provider);
            await session.LoadAsync(new(), false, NoPins, CancellationToken.None);
            Program.Equal(2, session.Chats.Count); Program.Equal("latest", session.Chats.Single(c => c.Id == "a").Title);
            Program.Check(session.FetchedAt is not null); Program.Equal("fixture source", session.SourceDescription);
            Program.Equal("next", session.NextCursor); Program.Check(session.CanReadMore); Program.Check(session.Error is null);
        });
        add("source sessions isolate simultaneous partial failures and duplicate raw IDs across account keys", async () =>
        {
            var codex = new HistorySourceSession(new Provider((_, _) => Task.FromResult(Page([Chat("same")]))));
            bool fail = true;
            var web = new HistorySourceSession(new Provider((_, _) => fail
                ? Task.FromException<HistoryPage>(new IOException("private contents must not escape"))
                : Task.FromResult(Page([Chat("same") with { Source = ChatSource.ChatGpt, AccountScope = "fixture-account" }]))));
            await Task.WhenAll(codex.LoadAsync(new(), false, NoPins, CancellationToken.None), web.LoadAsync(new(), false, NoPins, CancellationToken.None));
            Program.Equal(1, codex.Chats.Count); Program.Check(codex.Error is null); Program.Equal(0, web.Chats.Count);
            Program.Check(web.Error is not null && !web.Error.Contains("private", StringComparison.Ordinal));
            fail = false; await web.LoadAsync(new(), false, NoPins, CancellationToken.None);
            Program.Check(web.Error is null); Program.Equal(2, codex.Chats.Concat(web.Chats).DistinctBy(c => c.Key).Count());
            Program.Equal(1, codex.Chats.Concat(web.Chats).Select(c => c.Id).Distinct().Count());
            var otherAccount = web.Chats.Single() with { AccountScope = "different-account" };
            Program.Check(otherAccount.Key != web.Chats.Single().Key);
        });
        add("same-query refresh reloads the already browsed unique range and preserves paging", async () =>
        {
            bool refreshing = false;
            var provider = new Provider((query, _) => Task.FromResult(query.Cursor switch
            {
                null => Page([Chat("a", refreshing ? "new-a" : "old-a"), Chat("b")], "page2"),
                "page2" => Page([Chat("b"), Chat("c"), Chat("d")], "page3"),
                _ => Page([Chat("e")])
            }));
            var session = new HistorySourceSession(provider); var query = new HistoryQuery(PageSize: 2);
            await session.LoadAsync(query, false, NoPins, CancellationToken.None);
            await session.LoadAsync(query, true, NoPins, CancellationToken.None);
            Program.Equal(4, session.Chats.Count); int before = provider.Calls;
            refreshing = true; await session.LoadAsync(query, false, NoPins, CancellationToken.None);
            Program.Equal(before + 2, provider.Calls); Program.Equal(4, session.Chats.Count);
            Program.Equal("new-a", session.Chats.Single(c => c.Id == "a").Title); Program.Equal("page3", session.NextCursor);
        });
        add("query changes immediately clear old results and failed new searches cannot restore them", async () =>
        {
            var pending = Pending();
            var provider = new Provider((query, _) => query.Search == "new" ? pending.Task : Task.FromResult(Page([Chat("old")], "next")));
            var session = new HistorySourceSession(provider);
            await session.LoadAsync(new("old"), false, NoPins, CancellationToken.None);
            var changing = session.LoadAsync(new("new"), false, NoPins, CancellationToken.None);
            Program.Equal(0, session.Chats.Count); Program.Check(session.FetchedAt is null); Program.Equal("", session.SourceDescription);
            Program.Check(!session.CanReadMore);
            pending.SetException(new InvalidOperationException("sensitive source error")); await changing;
            Program.Equal(0, session.Chats.Count); Program.Check(session.FetchedAt is null);
            Program.Check(session.Error is not null && !session.Error.Contains("sensitive", StringComparison.Ordinal));
        });
        add("same-query errors retain previous rows and timestamp but disable more pages", async () =>
        {
            bool fail = false;
            var provider = new Provider((_, _) => fail ? Task.FromException<HistoryPage>(new InvalidOperationException("private")) : Task.FromResult(Page([Chat("old")], "next")));
            var session = new HistorySourceSession(provider);
            await session.LoadAsync(new(), false, NoPins, CancellationToken.None); var fetched = session.FetchedAt;
            fail = true; await session.LoadAsync(new(), false, NoPins, CancellationToken.None);
            Program.Equal("old", session.Chats.Single().Id); Program.Equal(fetched, session.FetchedAt);
            Program.Check(session.Error is not null); Program.Check(!session.CanReadMore); Program.Check(session.NextCursor is null);
            int calls = provider.Calls; await session.LoadAsync(new(), true, NoPins, CancellationToken.None); Program.Equal(calls, provider.Calls);
        });
        add("source session preserves safe provider incompatibility reasons and respects a caller deadline", async () =>
        {
            const string reason = "現在の保存履歴形式には対応していません。SaruCodexの更新が必要です。";
            bool stall = false; var pending = Pending();
            var session = new HistorySourceSession(new Provider((_, _) => stall ? pending.Task : Task.FromException<HistoryPage>(new IntegrationException(reason))));
            await session.LoadAsync(new(), false, NoPins, CancellationToken.None);
            Program.Equal(reason, session.Error); Program.Check(session.FetchedAt is null);
            stall = true; using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
            await session.LoadAsync(new(), false, NoPins, deadline.Token).WaitAsync(TimeSpan.FromSeconds(3));
            Program.Check(session.Error is not null && session.Error.Contains("タイムアウト", StringComparison.Ordinal));
            Program.Check(!session.CanReadMore); Program.Equal(0, session.Chats.Count);
            pending.SetResult(Page([Chat("late")]));
        });
        add("cancellation stops an uncooperative provider and late completion cannot populate results", async () =>
        {
            var pending = Pending(); using var cancel = new CancellationTokenSource();
            var session = new HistorySourceSession(new Provider((_, _) => pending.Task));
            var loading = session.LoadAsync(new(), false, NoPins, cancel.Token); cancel.Cancel();
            await loading.WaitAsync(TimeSpan.FromSeconds(3));
            Program.Check(session.Error is not null); Program.Check(session.FetchedAt is null); Program.Check(!session.CanReadMore);
            pending.SetResult(Page([Chat("late")])); await Task.Yield(); Program.Equal(0, session.Chats.Count);
        });
        add("superseded slow generation cannot overwrite a newer query or mark it failed", async () =>
        {
            var pending = Pending();
            var session = new HistorySourceSession(new Provider((query, _) => query.Search == "old" ? pending.Task : Task.FromResult(Page([Chat("new")]))));
            var old = session.LoadAsync(new("old"), false, NoPins, CancellationToken.None);
            await session.LoadAsync(new("new"), false, NoPins, CancellationToken.None);
            await old.WaitAsync(TimeSpan.FromSeconds(3));
            pending.SetResult(Page([Chat("old")])); await Task.Yield();
            Program.Equal("new", session.Chats.Single().Id); Program.Check(session.Error is null); Program.Check(session.FetchedAt is not null);
        });
        add("source session pin reads follow a changed selection and getter hides removed pin-only rows", async () =>
        {
            var pending = Pending(); string[] pins = ["old-pin"]; int pinCalls = 0;
            var provider = new Provider((query, _) => query.ThreadIds is null
                ? Task.FromResult(Page([Chat("recent")]))
                : ++pinCalls == 1 ? pending.Task : Task.FromResult(Page(query.ThreadIds.Select(id => Chat(id, "fresh pin")))));
            var session = new HistorySourceSession(provider);
            var loading = session.LoadAsync(new(), false, () => pins, CancellationToken.None);
            Program.Equal(1, pinCalls); pins = ["new-pin"];
            pending.SetResult(Page([Chat("old-pin")])); await loading;
            Program.Check(session.Chats.Select(c => c.Id).ToHashSet().SetEquals(["recent", "new-pin"]));
            Program.Equal(2, pinCalls);
            pins = []; Program.Equal("recent", session.Chats.Single().Id);
        });
        add("KeepVisible retains an unpinned old row during a pending refresh but query changes clear it", async () =>
        {
            string[] pins = ["old-pin"]; bool delay = false; var pending = Pending();
            var provider = new Provider((query, _) => query.ThreadIds is not null ? Task.FromResult(Page(query.ThreadIds.Select(id => Chat(id))))
                : delay ? pending.Task : Task.FromResult(Page([Chat("recent")])));
            var session = new HistorySourceSession(provider);
            await session.LoadAsync(new(), false, () => pins, CancellationToken.None);
            var oldPin = session.Chats.Single(c => c.Id == "old-pin"); delay = true;
            var loading = session.LoadAsync(new(), false, () => pins, CancellationToken.None);
            session.KeepVisible(oldPin); pins = [];
            Program.Check(session.Chats.Any(c => c.Id == "old-pin"));
            pending.SetResult(Page([Chat("recent", "refreshed")])); await loading;
            Program.Check(session.Chats.Any(c => c.Id == "old-pin"));
            delay = false; await session.LoadAsync(new("changed"), false, () => pins, CancellationToken.None);
            Program.Equal("recent", session.Chats.Single().Id);
        });
        add("source session rejects repeated or blank cursors without committing partial pages", async () =>
        {
            int calls = 0;
            var session = new HistorySourceSession(new Provider((_, _) => Task.FromResult(Page([Chat((++calls).ToString())], "cycle"))));
            await session.LoadAsync(new(), false, NoPins, CancellationToken.None); var fetched = session.FetchedAt;
            await session.LoadAsync(new(), true, NoPins, CancellationToken.None);
            Program.Equal("1", session.Chats.Single().Id); Program.Equal(fetched, session.FetchedAt); Program.Check(session.Error is not null); Program.Check(!session.CanReadMore);
            var blank = new HistorySourceSession(new Provider((_, _) => Task.FromResult(Page([Chat("rejected")], " "))));
            await blank.LoadAsync(new(), false, NoPins, CancellationToken.None);
            Program.Equal(0, blank.Chats.Count); Program.Check(blank.Error is not null);
        });
        add("an unpin during refresh cannot overwrite freshly fetched metadata for the same key", async () =>
        {
            string[] pins = ["shared"]; bool refresh = false; var pending = Pending();
            var old = Chat("shared", "old title");
            var fresh = old with { Title = "fresh title", UpdatedAt = DateTimeOffset.UnixEpoch.AddDays(1) };
            var session = new HistorySourceSession(new Provider((query, _) => query.ThreadIds is not null
                ? Task.FromResult(Page([old])) : refresh ? pending.Task : Task.FromResult(Page([old]))));
            await session.LoadAsync(new(), false, () => pins, CancellationToken.None);
            refresh = true; var loading = session.LoadAsync(new(), false, () => pins, CancellationToken.None);
            session.KeepVisible(old); pins = [];
            pending.SetResult(Page([fresh])); await loading;
            Program.Equal(1, session.Chats.Count); Program.Equal(fresh, session.Chats.Single());
        });
        add("source session bounds endlessly advancing pagination", async () =>
        {
            int count = 0;
            var provider = new Provider((_, _) => Task.FromResult(Page([Chat((++count).ToString())], "cursor-" + count)));
            var session = new HistorySourceSession(provider);
            await session.LoadAsync(new(), false, NoPins, CancellationToken.None);
            for (int page = 1; page <= HistorySourceSession.MaxPages && session.CanReadMore; page++)
                await session.LoadAsync(new(), true, NoPins, CancellationToken.None);
            Program.Equal(HistorySourceSession.MaxPages, provider.Calls); Program.Check(session.Error is not null);
            Program.Check(!session.CanReadMore); Program.Equal(HistorySourceSession.MaxPages - 1, session.Chats.Count);
        });
        add("malformed pinned record scope fails atomically and preserves the prior successful history", async () =>
        {
            bool malformed = false; string[] pins = ["pin"];
            var provider = new Provider((query, _) => Task.FromResult(query.ThreadIds is null
                ? Page([Chat(malformed ? "new" : "old")])
                : Page([malformed ? Chat("pin") with { Source = ChatSource.ChatGpt, AccountScope = null } : Chat("pin")])));
            var session = new HistorySourceSession(provider);
            await session.LoadAsync(new(), false, () => pins, CancellationToken.None); var fetched = session.FetchedAt;
            malformed = true; await session.LoadAsync(new(), false, () => pins, CancellationToken.None);
            Program.Check(session.Chats.Select(c => c.Id).ToHashSet().SetEquals(["old", "pin"]));
            Program.Equal(fetched, session.FetchedAt); Program.Check(session.Error is not null);
        });
    }

    private static IReadOnlyCollection<string> NoPins() => Array.Empty<string>();
    private static ChatRecord Chat(string id, string? title = null) => new(id, title ?? "Title " + id, @"C:\fixture", "", DateTimeOffset.UnixEpoch, false, false);
    private static HistoryPage Page(IEnumerable<ChatRecord> chats, string? cursor = null) => new(chats.ToArray(), cursor, "fixture source");
    private static TaskCompletionSource<HistoryPage> Pending() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private sealed class Provider(Func<HistoryQuery, CancellationToken, Task<HistoryPage>> read) : IHistoryProvider
    {
        public int Calls { get; private set; }
        public Task<HistoryPage> ReadPageAsync(HistoryQuery query, CancellationToken cancellationToken) { Calls++; return read(query, cancellationToken); }
    }
}
