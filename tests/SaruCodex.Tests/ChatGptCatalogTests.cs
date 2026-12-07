using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SaruCodex.Core;
using SaruCodex.Core.History;

namespace SaruCodex.Tests;

internal static class ChatGptCatalogTests
{
    private const string Schema = "CREATE TABLE local_thread_catalog_hosts(host_id TEXT,host_kind TEXT);"
        + "CREATE TABLE local_thread_catalog(host_id TEXT,thread_id TEXT,display_title TEXT,source_updated_at REAL,source_kind TEXT,missing_candidate INTEGER,project_id TEXT);";
    private const string Host = "chatgpt:fixture-account:fixture-user";
    private const string OtherHost = "chatgpt:other-account:other-user";
    private const double Stamp = 1796612400.125;

    public static void Register(Action<string, Func<Task>> add)
    {
        add("ChatGPT fractional keyset keeps tied and adjacent binary64 timestamps exactly once", async () =>
        {
            using var f = new Fixture();
            f.Insert(1, updated: Stamp); f.Insert(2, updated: Stamp);
            f.Insert(3, updated: Math.BitIncrement(Stamp)); f.Insert(4, updated: Math.BitDecrement(Stamp));
            var ids = new List<string>(); string? cursor = null; var pages = 0;
            do
            {
                var page = await Read(f, new(PageSize: 1, Cursor: cursor));
                ids.AddRange(page.Chats.Select(chat => chat.Id)); cursor = page.NextCursor;
                Program.Check(++pages <= 4, "fractional cursor did not progress");
            } while (cursor is not null);
            Program.Check(ids.SequenceEqual(new[] { 3, 2, 1, 4 }.Select(Id)));
            var full = await Read(f);
            Program.Check(full.Chats[0].UpdatedAt > full.Chats[1].UpdatedAt);
            Program.Check(full.Chats[2].UpdatedAt > full.Chats[3].UpdatedAt);
            Program.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1796612400125), full.Chats[1].UpdatedAt);
            Program.Check((await Read(f, new(PageSize: 4))).NextCursor is null);
        });
        add("ChatGPT duplicate IDs use latest metadata before paging and searching", async () =>
        {
            using var f = new Fixture(); f.Insert(1, title: "old", updated: Stamp - 1);
            f.Insert(1, title: "latest", updated: Stamp); f.Insert(2, updated: Stamp - 2);
            f.Execute($"INSERT INTO local_thread_catalog_hosts VALUES({Quote(Host)},'chatgpt');");
            var first = await Read(f, new(PageSize: 1)); Program.Equal("latest", first.Chats.Single().Title);
            var second = await Read(f, new(PageSize: 1, Cursor: first.NextCursor));
            Program.Equal(Id(2), second.Chats.Single().Id); Program.Check(second.NextCursor is null);
            Program.Equal(0, (await Read(f, new(Search: "old"))).Chats.Count);
        });
        add("ChatGPT records retain title and source but do not invent runtime folder or summary", async () =>
        {
            using var f = new Fixture(); f.Insert(1, title: "  元のタイトル 日本語  ", project: "project-only-id");
            var page = await Read(f); var chat = page.Chats.Single();
            Program.Equal("  元のタイトル 日本語  ", chat.Title);
            Program.Equal(ChatSource.ChatGpt, chat.Source); Program.Equal(Host, chat.AccountScope); Program.Equal(Host, chat.Host);
            Program.Equal("project-only-id", chat.Project); Program.Check(chat.ProjectReferenceName is null);
            Program.Equal("", chat.Summary); Program.Equal("", chat.WorkingDirectory);
            Program.Equal(RuntimeState.Unknown, chat.State); Program.Check(chat.StateObservedAt is null);
            Program.Check(!chat.Archived && !chat.IsSubagent && chat.ParentId is null);
            Program.Check(page.SourceDescription.Contains("全履歴ではありません") && page.SourceDescription.Contains("未確認"));
            Program.Check(!page.SourceDescription.Contains(Host));
        });
        add("ChatGPT accounts are explicit stable masked scopes without automatic fallback", async () =>
        {
            using var f = new Fixture(); f.Insert(1, title: "first"); f.AddHost(OtherHost); f.Insert(1, host: OtherHost, title: "second");
            f.AddHost("codex:fixture", "codex"); f.AddHost("CHATGPT:uppercase", "ChatGPT");
            var accounts = await ChatGptCatalogProvider.ReadAccountsAsync(f.Root, CancellationToken.None);
            Program.Equal(2, accounts.Count); Program.Equal(2, accounts.Select(account => account.Label).Distinct().Count());
            Program.Check(accounts.All(account => account.Label.StartsWith("キャッシュ ") && !account.Label.Contains("fixture") && !account.Label.Contains(":") && account.Label.Length == 14));
            var again = await ChatGptCatalogProvider.ReadAccountsAsync(f.Root, CancellationToken.None);
            Program.Check(accounts.SequenceEqual(again));
            await Program.Throws<IntegrationException>(() => Read(f));
            var first = (await Read(f, host: Host)).Chats.Single(); var second = (await Read(f, host: OtherHost)).Chats.Single();
            Program.Equal("first", first.Title); Program.Equal("second", second.Title); Program.Check(first.Key != second.Key);
            await Program.Throws<IntegrationException>(() => Read(f, host: "missing"));
            f.Execute($"DELETE FROM local_thread_catalog_hosts WHERE host_id={Quote(Host)};");
            await Program.Throws<IntegrationException>(() => Read(f, host: Host));
        });
        add("ChatGPT source host and missing-candidate filters are strict and age is not re-filtered", async () =>
        {
            using var f = new Fixture(); f.Insert(1, updated: 946684800);
            f.Insert(2, source: "codex"); f.Insert(3, source: "ChatGPT"); f.Insert(4, missing: 1);
            f.Insert(5, host: "unknown"); f.AddHost("codex-host", "codex"); f.Insert(6, host: "codex-host");
            var current = await Read(f); Program.Equal(Id(1), current.Chats.Single().Id);
            Program.Equal(1, (await Read(f, new(Archive: ArchiveFilter.All, IncludeSubagents: true))).Chats.Count);
            var archived = await Read(f, new(Archive: ArchiveFilter.Archived));
            Program.Equal(0, archived.Chats.Count); Program.Check(archived.NextCursor is null && archived.SourceDescription.Contains("アーカイブ済み"));
        });
        add("ChatGPT search escapes SQL patterns and binds injection text literally", async () =>
        {
            using var f = new Fixture(); f.Insert(1, title: "50%_done\\title ' OR 1=1 --"); f.Insert(2, title: "other");
            foreach (string term in new[] { "%", "_", "\\", "' OR 1=1 --", "  50%  " })
                Program.Equal(Id(1), (await Read(f, new(Search: term))).Chats.Single().Id);
            Program.Equal(0, (await Read(f, new(Search: "absent"))).Chats.Count);
            await Program.Throws<IntegrationException>(() => Read(f, new(Search: "x\0y")));
        });
        add("ChatGPT ID lookup handles empty sets normalization bound values and per-query limit", async () =>
        {
            using var f = new Fixture(); f.Insert(1); f.Insert(2);
            Program.Equal(2, (await Read(f, new(ThreadIds: null))).Chats.Count);
            foreach (IReadOnlyList<string> ids in new IReadOnlyList<string>[] { [], ["", " ", null!], ["' OR 1=1 --", "%"] })
                Program.Equal(0, (await Read(f, new(ThreadIds: ids))).Chats.Count);
            Program.Equal(Id(1), (await Read(f, new(ThreadIds: [" " + Id(1) + " ", Id(1), ""]))).Chats.Single().Id);
            Program.Equal(0, (await Read(f, new(Search: "absent", ThreadIds: [Id(1)]))).Chats.Count);
            Program.Equal(2, (await Read(f, new(ThreadIds: Enumerable.Range(1, 500).Select(Id).ToArray()))).Chats.Count);
            Program.Equal(1, (await Read(f, new(ThreadIds: Enumerable.Repeat(Id(1), 700).ToArray()))).Chats.Count);
            await Program.Throws<IntegrationException>(() => Read(f, new(ThreadIds: Enumerable.Range(1, 501).Select(Id).ToArray())));
            await Program.Throws<IntegrationException>(() => Read(f, new(ThreadIds: [Id(1) + "\0suffix"])));
        });
        add("ChatGPT cursors reject changed path account query scope and malformed contents", async () =>
        {
            using var f = new Fixture(); using var other = new Fixture();
            f.Insert(1); f.Insert(2); f.AddHost(OtherHost); f.Insert(1, host: OtherHost);
            var query = new HistoryQuery(PageSize: 1, ThreadIds: [Id(1), Id(2)]);
            var first = await Read(f, query, Host); Program.Check(first.NextCursor is not null);
            var next = query with { Cursor = first.NextCursor, ThreadIds = [Id(2), " " + Id(1) + " ", Id(2)] };
            Program.Equal(Id(1), (await Read(f, next, Host)).Chats.Single().Id);
            foreach (var changed in new[] { next with { Search = "other" }, next with { Archive = ArchiveFilter.All }, next with { IncludeSubagents = true }, next with { ThreadIds = null } })
                await Program.Throws<IntegrationException>(() => Read(f, changed, Host));
            await Program.Throws<IntegrationException>(() => Read(f, next, OtherHost));
            await Program.Throws<IntegrationException>(() => Read(other, next, Host));
            foreach (string bad in new[] { "bad-base64", new string('a', 8193), Convert.ToBase64String("{}"u8.ToArray()) })
                await Program.Throws<IntegrationException>(() => Read(f, new(Cursor: bad), Host));
        });
        add("ChatGPT schema is checked per read and optional project metadata may be absent", async () =>
        {
            using var f = new Fixture(); f.Insert(1); var provider = new ChatGptCatalogProvider(f.Root);
            Program.Equal(1, (await provider.ReadPageAsync(new(), CancellationToken.None)).Chats.Count);
            f.Execute("ALTER TABLE local_thread_catalog RENAME COLUMN missing_candidate TO changed_field;");
            await Program.Throws<IntegrationException>(() => provider.ReadPageAsync(new(), CancellationToken.None));
            await Program.Throws<IntegrationException>(() => ChatGptCatalogProvider.ReadAccountsAsync(f.Root, CancellationToken.None));
            using var optional = new Fixture(Schema.Replace(",project_id TEXT", ""));
            optional.Execute($"INSERT INTO local_thread_catalog VALUES({Quote(Host)},{Quote(Id(1))},'title',1,'chatgpt',0);");
            Program.Check((await Read(optional)).Chats.Single().Project is null);
            using var badHosts = new Fixture(Schema.Replace("host_kind TEXT", "new_kind TEXT"), addHost: false);
            await Program.Throws<IntegrationException>(() => Read(badHosts));
        });
        add("ChatGPT malformed ID and null text or out-of-range time fail instead of disappearing", async () =>
        {
            foreach (string invalidTime in new[] { "NULL", "'unknown'", "1e300", "-62135596801", "253402300800" })
            {
                using var f = new Fixture(); f.Insert(1); f.Insert(2);
                f.Execute($"UPDATE local_thread_catalog SET source_updated_at={invalidTime} WHERE thread_id={Quote(Id(1))};");
                await Program.Throws<IntegrationException>(() => Read(f, new(PageSize: 1)));
                Program.Equal(Id(2), (await Read(f, new(ThreadIds: [Id(2)]))).Chats.Single().Id);
            }
            foreach (string invalidId in new[] { "NULL", "''", "'not-a-uuid'", Quote(Id(1)) + " || char(0) || 'extra'" })
            {
                using var f = new Fixture(); f.Insert(1);
                f.Execute($"UPDATE local_thread_catalog SET thread_id={invalidId};");
                await Program.Throws<IntegrationException>(() => Read(f));
            }
        });
        add("ChatGPT no hosts malformed hosts and missing DB fail without creating data", async () =>
        {
            using var f = new Fixture(addHost: false);
            Program.Equal(0, (await ChatGptCatalogProvider.ReadAccountsAsync(f.Root, CancellationToken.None)).Count);
            await Program.Throws<IntegrationException>(() => Read(f));
            f.Execute("INSERT INTO local_thread_catalog_hosts VALUES(NULL,'chatgpt');");
            await Program.Throws<IntegrationException>(() => ChatGptCatalogProvider.ReadAccountsAsync(f.Root, CancellationToken.None));
            string absent = Path.Combine(f.Root, "absent");
            await Program.Throws<IntegrationException>(() => new ChatGptCatalogProvider(absent).ReadPageAsync(new(), CancellationToken.None));
            await Program.Throws<IntegrationException>(() => ChatGptCatalogProvider.ReadAccountsAsync(absent, CancellationToken.None));
            Program.Check(!Directory.Exists(absent));
        });
        add("ChatGPT cancelled and invalid queries are rejected", async () =>
        {
            using var f = new Fixture(); f.Insert(1);
            using var token = new CancellationTokenSource(); token.Cancel();
            await Program.Throws<OperationCanceledException>(() => new ChatGptCatalogProvider(f.Root).ReadPageAsync(new(), token.Token));
            await Program.Throws<OperationCanceledException>(() => ChatGptCatalogProvider.ReadAccountsAsync(f.Root, token.Token));
            foreach (int size in new[] { -1, 0, 501 }) await Program.Throws<IntegrationException>(() => Read(f, new(PageSize: size)));
            await Program.Throws<IntegrationException>(() => Read(f, new(Archive: (ArchiveFilter)999)));
        });
        add("ChatGPT database busy timeout and in-flight cancellation are bounded", async () =>
        {
            using var f = new Fixture(); f.Insert(1); using var writer = f.Hold("BEGIN EXCLUSIVE;");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await Program.Throws<IntegrationException>(() => Read(f));
            Program.Check(clock.Elapsed < TimeSpan.FromSeconds(4));
            using var token = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)); clock.Restart();
            await Program.Throws<OperationCanceledException>(() => new ChatGptCatalogProvider(f.Root).ReadPageAsync(new(), token.Token));
            Program.Check(clock.Elapsed < TimeSpan.FromSeconds(4));
        });
        add("ChatGPT reads committed WAL without changing database or WAL", async () =>
        {
            using var f = new Fixture();
            using var writer = f.Hold("PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; " + InsertSql(1));
            string wal = f.DatabasePath + "-wal"; Program.Check(File.Exists(wal));
            byte[] before = SharedHash(f.DatabasePath), walBefore = SharedHash(wal);
            Program.Equal(Id(1), (await Read(f)).Chats.Single().Id);
            await ChatGptCatalogProvider.ReadAccountsAsync(f.Root, CancellationToken.None);
            Program.Check(before.SequenceEqual(SharedHash(f.DatabasePath)) && walBefore.SequenceEqual(SharedHash(wal)));
        });
    }

    private static string Id(int value) => "00000000-0000-4000-8000-" + value.ToString("D12", CultureInfo.InvariantCulture);
    private static Task<HistoryPage> Read(Fixture fixture, HistoryQuery? query = null, string? host = null)
        => new ChatGptCatalogProvider(fixture.Root, host).ReadPageAsync(query ?? new(), CancellationToken.None);
    private static string Quote(string? value) => value is null ? "NULL" : "'" + value.Replace("'", "''") + "'";
    private static string InsertSql(int id, string title = "title", double updated = Stamp, string host = Host, string source = "chatgpt", int missing = 0, string? project = null)
        => $"INSERT INTO local_thread_catalog VALUES({Quote(host)},{Quote(Id(id))},{Quote(title)},{updated.ToString("R", CultureInfo.InvariantCulture)},{Quote(source)},{missing},{Quote(project)});";
    private static byte[] SharedHash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return SHA256.HashData(stream);
    }

    // Write access exists only in this disposable fixture under a newly created temp directory.
    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "SaruCodex.ChatGpt.Tests-" + Guid.NewGuid().ToString("N"));
        public string DatabasePath => Path.Combine(Root, "sqlite", "codex.db");
        public Fixture(string schema = Schema, bool addHost = true)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!); Execute(schema);
            if (addHost) AddHost(Host);
        }
        public void AddHost(string host, string kind = "chatgpt") => Execute($"INSERT INTO local_thread_catalog_hosts VALUES({Quote(host)},{Quote(kind)});");
        public void Insert(int id, string title = "title", double updated = Stamp, string host = Host, string source = "chatgpt", int missing = 0, string? project = null)
            => Execute(InsertSql(id, title, updated, host, source, missing, project));
        public void Execute(string sql) { using var connection = Hold(sql); }
        public IDisposable Hold(string sql)
        {
            int result = sqlite3_open_v2(DatabasePath, out var db, 2 | 4, IntPtr.Zero);
            if (result != 0) { sqlite3_close(db); throw new InvalidOperationException("Fixture database open failed"); }
            result = sqlite3_exec(db, sql, IntPtr.Zero, IntPtr.Zero, out var error);
            if (error != IntPtr.Zero) sqlite3_free(error);
            if (result != 0) { sqlite3_close(db); throw new InvalidOperationException("Fixture SQL failed: " + result); }
            return new HeldWriter(db);
        }
        private sealed class HeldWriter(IntPtr database) : IDisposable { public void Dispose() => sqlite3_close(database); }
        public void Dispose()
        {
            string root = Path.GetFullPath(Root), temp = Path.GetFullPath(Path.GetTempPath());
            if (!root.StartsWith(temp, StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(root).StartsWith("SaruCodex.ChatGpt.Tests-", StringComparison.Ordinal))
                throw new InvalidOperationException("Unsafe fixture cleanup path");
            Directory.Delete(root, true);
        }
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string filename, out IntPtr db, int flags, IntPtr vfs);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr argument, out IntPtr error);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_close(IntPtr db);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void sqlite3_free(IntPtr pointer);
    }
}
