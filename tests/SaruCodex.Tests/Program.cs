using SaruCodex.Core;

namespace SaruCodex.Tests;

internal static class Program
{
    private static readonly List<(string Name, Func<Task> Run)> Tests = [];
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-07T12:00:00+09:00");
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(90);

    public static async Task<int> Main(string[] args)
    {
        if (args.Length > 0)
        {
            if (args.Length == 2 && args[0] == "--probe") return await Probe.RunAsync(args[1]);
            if (args.Length == 2 && args[0] == "--probe-pins") return await Probe.CheckPinnedHistoryAsync(args[1]);
            if (args.Length == 2 && args[0] == "--probe-chatgpt") return await Probe.CheckChatGptAsync(args[1]);
            if (args.Length == 2 && args[0] == "--probe-messages") return await Probe.CheckMessagesAsync(args[1]);
            if (args.Length == 1 && args[0] == "--check-updates") return await Probe.CheckUpdatesAsync();
            Console.Error.WriteLine("Usage: SaruCodex.Tests [--probe <codexHome> | --probe-pins <codexHome> | --probe-chatgpt <codexHome> | --probe-messages <codexHome> | --check-updates]"); return 2;
        }
        ModelTests();
        SourceIdentityTests.Register(Add);
        HistoryTests.Register(Add);
        RolloutMessageTests.Register(Add);
        ChatGptCatalogTests.Register(Add);
        HistorySourceSessionTests.Register(Add);
        PinnedHistoryReaderTests.Register(Add);
        LiveTests.Register(Add);
        UpdateTests.Register(Add);
        var failed = 0;
        foreach (var (name, run) in Tests)
        {
            try { await run(); Console.WriteLine($"PASS {name}"); }
            catch (Exception ex) { failed++; Console.WriteLine($"FAIL {name}: {ex.GetType().Name}: {ex.Message}"); }
        }
        Console.WriteLine($"{Tests.Count - failed}/{Tests.Count} passed");
        return failed == 0 ? 0 : 1;
    }

    internal static void Add(string name, Func<Task> test) => Tests.Add((name, test));
    private static void Sync(string name, Action test) => Add(name, () => { test(); return Task.CompletedTask; });
    internal static void Check(bool condition, string message = "Assertion failed")
    { if (!condition) throw new InvalidOperationException(message); }
    internal static void Equal<T>(T expected, T actual)
    { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new InvalidOperationException($"Expected {expected}, received {actual}"); }
    internal static async Task Throws<T>(Func<Task> action) where T : Exception
    {
        try { await action(); } catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}");
    }
    private static ChatRecord Chat(string id = "a") => new(id, "元の日本語タイトル", @"C:\work\Project", "保存された説明", Now, false, false);
    private static LiveSnapshot Snapshot(ConnectionState connection, DateTimeOffset? at = null, params ChatRecord[] chats)
        => new(connection, chats, "test", at ?? Now);

    private static void ModelTests()
    {
        Sync("explicit runtime values map individually", () =>
        {
            Equal(RuntimeState.Active, RuntimeStates.Parse("active"));
            Equal(RuntimeState.Idle, RuntimeStates.Parse("idle"));
            Equal(RuntimeState.NotLoaded, RuntimeStates.Parse("notLoaded"));
            Equal(RuntimeState.WaitingForInput, RuntimeStates.Parse("waitingForInput"));
            Equal(RuntimeState.WaitingForApproval, RuntimeStates.Parse("waitingForApproval"));
            Equal(RuntimeState.Error, RuntimeStates.Parse("error"));
        });
        Sync("unknown runtime and completion words remain unknown", () =>
        {
            foreach (var value in new[] { null, "", "completed", "Active", "approved", "futureState" })
                Equal(RuntimeState.Unknown, RuntimeStates.Parse(value));
        });
        Sync("runtime labels distinguish idle unloaded error and unknown without business completion", () =>
        {
            var values = Enum.GetValues<RuntimeState>().Select(RuntimeStates.Label).ToArray();
            Equal(values.Length, values.Distinct().Count());
            Check(values.All(v => !v.Contains("完了")));
        });
        Sync("history alone cannot contribute runtime or current project", () =>
        {
            var record = Chat() with { State = RuntimeState.Active, StateObservedAt = Now, Project = "old-project" };
            var merged = ChatMerge.Combine([record], Snapshot(ConnectionState.HistoryOnly), Now, MaxAge).Single();
            Equal(RuntimeState.Unknown, merged.State); Check(merged.StateObservedAt is null); Check(merged.Project is null);
        });
        Sync("duplicate chat IDs merge history and fresh live records", () =>
        {
            var record = Chat();
            var live = record with { Title = "Live title unchanged", Summary = "Live summary", State = RuntimeState.Active, Project = "live-project" };
            var merged = ChatMerge.Combine([record, record], Snapshot(ConnectionState.Live, null, live, live), Now, MaxAge);
            Equal(1, merged.Count); Equal(live.Title, merged[0].Title); Equal(live.Summary, merged[0].Summary);
            Equal(RuntimeState.Active, merged[0].State); Equal("live-project", merged[0].Project); Equal(Now, merged[0].StateObservedAt);
        });
        Sync("live-only chats remain visible and sorted", () =>
        {
            var newer = Chat("b") with { UpdatedAt = Now.AddMinutes(1), State = RuntimeState.Idle };
            var merged = ChatMerge.Combine([Chat()], Snapshot(ConnectionState.Live, null, newer), Now, MaxAge);
            Equal(2, merged.Count); Equal("b", merged[0].Id);
        });
        Sync("disconnection invalidates previously active states immediately", () =>
        {
            foreach (var state in new[] { ConnectionState.Unavailable, ConnectionState.TimedOut, ConnectionState.Incompatible, ConnectionState.HistoryOnly })
            {
                var chat = Chat() with { State = RuntimeState.Active, StateObservedAt = Now };
                var merged = ChatMerge.Combine([chat], Snapshot(state, null, chat), Now, MaxAge).Single();
                Equal(RuntimeState.Unknown, merged.State); Check(merged.StateObservedAt is null);
            }
        });
        Sync("expired snapshots cannot be shown as current", () =>
        {
            var active = Chat() with { State = RuntimeState.Active };
            var result = ChatMerge.Combine([Chat()], Snapshot(ConnectionState.Live, Now - MaxAge - TimeSpan.FromTicks(1), active), Now, MaxAge);
            Equal(RuntimeState.Unknown, result.Single().State);
        });
        Sync("future snapshot clock skew is rejected", () =>
        {
            var active = Chat() with { State = RuntimeState.Active };
            Equal(RuntimeState.Unknown, ChatMerge.Combine([Chat()], Snapshot(ConnectionState.Live, Now.AddMinutes(10), active), Now, MaxAge).Single().State);
        });
        Sync("blank IDs are not added to the list", () =>
        {
            Equal(0, ChatMerge.Combine([Chat("")], Snapshot(ConnectionState.Live, null, Chat(" ")), Now, MaxAge).Count);
        });
        Sync("search covers title description and working folder", () =>
        {
            foreach (var q in new[] { "日本語", "説明", "project", " C:\\work " })
                Check(ChatMerge.Matches(Chat(), q, ViewFilter.All, false, Now));
            Check(!ChatMerge.Matches(Chat(), "not present", ViewFilter.All, false, Now));
        });
        Sync("subagents hidden by default and available explicitly", () =>
        {
            var subagent = Chat() with { IsSubagent = true };
            Check(!ChatMerge.Matches(subagent, "", ViewFilter.All, false, Now));
            Check(ChatMerge.Matches(subagent, "", ViewFilter.All, true, Now));
        });
        Sync("attention filter requires an explicit waiting state", () =>
        {
            foreach (var state in Enum.GetValues<RuntimeState>())
                Equal(state is RuntimeState.WaitingForInput or RuntimeState.WaitingForApproval,
                    ChatMerge.Matches(Chat() with { State = state }, "", ViewFilter.NeedsAttention, false, Now));
        });
        Sync("active recent and archive filters respect their scope", () =>
        {
            Check(ChatMerge.Matches(Chat() with { State = RuntimeState.Active }, "", ViewFilter.Active, false, Now));
            Check(!ChatMerge.Matches(Chat(), "", ViewFilter.Active, false, Now));
            Check(!ChatMerge.Matches(Chat() with { UpdatedAt = Now.AddDays(-8) }, "", ViewFilter.Recent, false, Now));
            Check(ChatMerge.Matches(Chat() with { Archived = true }, "", ViewFilter.Archived, false, Now));
            Check(!ChatMerge.Matches(Chat() with { Archived = true }, "", ViewFilter.All, false, Now));
        });
        Sync("deep link uses only canonical technical ID in codex scheme", () =>
        {
            // Synthetic fixture ID, never submitted to any external endpoint.
            const string id = "00000000-0000-4000-8000-000000000001";
            var uri = ChatLink.Create(id); Equal("codex", uri.Scheme); Equal("threads", uri.Host);
            Equal("/" + id, uri.AbsolutePath); Equal("", uri.Query); Equal("", uri.Fragment);
        });
        Add("deep link rejects shell and URL injection", async () =>
        {
            foreach (var value in new[] { "", "new", "../../../settings", "https://example.com", "id&calc.exe", "00000000-0000-4000-8000-000000000001?x=1", "00000000-0000-4000-8000-000000000001#x" })
                await Throws<IntegrationException>(() => { ChatLink.Create(value); return Task.CompletedTask; });
        });
    }
}
