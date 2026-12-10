using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SaruCodex.Core;
using SaruCodex.Core.History;

namespace SaruCodex.Tests;

internal static class HistoryTests
{
    private const string Schema = "CREATE TABLE threads (id TEXT PRIMARY KEY,title TEXT,cwd TEXT,source TEXT,archived INTEGER,updated_at INTEGER,updated_at_ms INTEGER,name TEXT,preview TEXT,thread_source TEXT,agent_path TEXT,attached_thread_parent_id TEXT);";
    private const string ProjectSchema = "CREATE TABLE projects(id TEXT,name TEXT); CREATE TABLE project_roots(project_id TEXT,path TEXT);";
    private const long Stamp = 1796612400000;
    public static void Register(Action<string, Func<Task>> add)
    {
        add("history keyset pages include all IDs exactly once with tied timestamps", async () =>
        {
            using var fixture = new Fixture();
            for (int i = 1; i <= 7; i++) fixture.Insert(i.ToString(), updated: Stamp - i / 3);
            var provider = new SqliteHistoryProvider(fixture.Root); var ids = new List<string>(); string? cursor = null;
            int pageCount = 0;
            do
            {
                var page = await provider.ReadPageAsync(new HistoryQuery(PageSize: 2, Cursor: cursor), CancellationToken.None);
                ids.AddRange(page.Chats.Select(c => c.Id)); cursor = page.NextCursor;
                Program.Check(++pageCount < 10, "cursor failed to progress");
            } while (cursor is not null);
            Program.Equal(7, ids.Count); Program.Equal(7, ids.Distinct().Count());
            Program.Check(ids.SequenceEqual(["2", "1", "5", "4", "3", "7", "6"]), "timestamp and ID order is unstable");
        });
        add("history exact page boundary has no false next page", async () =>
        {
            using var fixture = new Fixture(); fixture.Insert("1"); fixture.Insert("2");
            var page = await Read(fixture, new HistoryQuery(PageSize: 2));
            Program.Equal(2, page.Chats.Count); Program.Check(page.NextCursor is null);
        });
        add("history ID selection distinguishes null empty and normalized duplicate IDs", async () =>
        {
            using var fixture = new Fixture(); fixture.Insert("a"); fixture.Insert("b"); fixture.Insert("c");
            Program.Equal(3, (await Read(fixture, new HistoryQuery(ThreadIds: null))).Chats.Count);
            foreach (var ids in new IReadOnlyList<string>[] { [], ["", " ", "\t\r\n", null!], ["missing"] })
            {
                var page = await Read(fixture, new HistoryQuery(ThreadIds: ids));
                Program.Equal(0, page.Chats.Count); Program.Check(page.NextCursor is null);
            }
            var selected = await Read(fixture, new HistoryQuery(ThreadIds: [" b ", "a", "b", "", "\ta\n"]));
            Program.Check(selected.Chats.Select(chat => chat.Id).SequenceEqual(["b", "a"]));
        });
        add("history ID selection preserves search archive and subagent conditions", async () =>
        {
            using var fixture = new Fixture();
            fixture.Insert("selected", name: "target"); fixture.Insert("unselected", name: "target");
            fixture.Insert("different-title", name: "other"); fixture.Insert("archived", name: "target", archived: true);
            fixture.Insert("child", name: "target", threadSource: "subagent");
            string[] ids = ["selected", "different-title", "archived", "child"];
            var query = new HistoryQuery(Search: "target", ThreadIds: ids);
            Program.Equal("selected", (await Read(fixture, query)).Chats.Single().Id);
            Program.Equal("archived", (await Read(fixture, query with { Archive = ArchiveFilter.Archived })).Chats.Single().Id);
            var withChildren = await Read(fixture, query with { IncludeSubagents = true });
            Program.Check(withChildren.Chats.Select(chat => chat.Id).ToHashSet().SetEquals(["selected", "child"]));
            var all = await Read(fixture, query with { Archive = ArchiveFilter.All, IncludeSubagents = true });
            Program.Check(all.Chats.Select(chat => chat.Id).ToHashSet().SetEquals(["selected", "archived", "child"]));
        });
        add("history ID selection binds values literally and rejects embedded terminators", async () =>
        {
            using var fixture = new Fixture(); fixture.Insert("ordinary");
            const string unusual = "literal') OR 1=1 --";
            fixture.Insert(unusual);
            Program.Equal(unusual, (await Read(fixture, new HistoryQuery(ThreadIds: [unusual]))).Chats.Single().Id);
            Program.Equal(0, (await Read(fixture, new HistoryQuery(ThreadIds: ["' OR 1=1 --", "%", "_"]))).Chats.Count);
            await Program.Throws<IntegrationException>(() => Read(fixture, new HistoryQuery(ThreadIds: ["ordinary\0different"])));
        });
        add("history ID selection limits unique IDs per query instead of duplicate input count", async () =>
        {
            using var fixture = new Fixture(); fixture.Insert("id-0"); fixture.Insert("id-499");
            var ids = Enumerable.Range(0, 500).Select(i => "id-" + i).ToArray();
            Program.Equal(2, (await Read(fixture, new HistoryQuery(ThreadIds: ids))).Chats.Count);
            Program.Equal(1, (await Read(fixture, new HistoryQuery(ThreadIds: Enumerable.Repeat("id-0", 750).ToArray()))).Chats.Count);
            Program.Equal(2, (await Read(fixture, new HistoryQuery(ThreadIds: ids.Concat(["id-0", " "]).ToArray()))).Chats.Count);
            await Program.Throws<IntegrationException>(() => Read(fixture, new HistoryQuery(ThreadIds: ids.Append("id-500").ToArray())));
        });
        add("history ID cursor accepts equivalent sets and rejects different selections", async () =>
        {
            using var fixture = new Fixture(); fixture.Insert("a"); fixture.Insert("b"); fixture.Insert("c"); fixture.Insert("d");
            var first = await Read(fixture, new HistoryQuery(PageSize: 1, ThreadIds: ["c", "b", "a", "c"]));
            Program.Equal("c", first.Chats.Single().Id); Program.Check(first.NextCursor is not null);
            var next = await Read(fixture, new HistoryQuery(PageSize: 1, Cursor: first.NextCursor, ThreadIds: [" a ", "", "b", "c"]));
            Program.Equal("b", next.Chats.Single().Id);
            foreach (var ids in new IReadOnlyList<string>?[] { null, [], ["a", "b"], ["a", "b", "d"] })
                await Program.Throws<IntegrationException>(() => Read(fixture, new HistoryQuery(Cursor: first.NextCursor, ThreadIds: ids)));
            var unrestricted = await Read(fixture, new HistoryQuery(PageSize: 1));
            await Program.Throws<IntegrationException>(() => Read(fixture, new HistoryQuery(Cursor: unrestricted.NextCursor, ThreadIds: ["a", "b", "c", "d"])));
        });
        add("history ID paging returns older selected chats with identical record details", async () =>
        {
            using var fixture = new Fixture(); fixture.Execute(ProjectSchema);
            fixture.AddProject("project", "保存されたプロジェクト", @"C:\work");
            for (int i = 0; i < 8; i++) fixture.Insert("id-" + i, name: "Title " + i, preview: "Preview " + i, cwd: @"C:\work", updated: Stamp - i);
            var all = (await Read(fixture)).Chats.ToDictionary(chat => chat.Id);
            string[] selected = ["id-3", "id-5", "id-7"];
            var received = new List<ChatRecord>(); string? cursor = null;
            do
            {
                var page = await Read(fixture, new HistoryQuery(PageSize: 2, Cursor: cursor, ThreadIds: selected));
                received.AddRange(page.Chats); cursor = page.NextCursor;
            } while (cursor is not null);
            Program.Check(received.Select(chat => chat.Id).SequenceEqual(selected));
            foreach (var chat in received) Program.Equal(all[chat.Id], chat);
            Program.Equal(3, received.Select(chat => chat.Id).Distinct().Count());
        });
        add("history title uses original name and falls back to title", async () =>
        {
            using var fixture = new Fixture(); fixture.Insert("1", title: "initial prompt", name: "元チャット名"); fixture.Insert("2", title: "元のtitle", name: "");
            var chats = (await Read(fixture)).Chats.ToDictionary(c => c.Id);
            Program.Equal("元チャット名", chats["1"].Title); Program.Equal("元のtitle", chats["2"].Title);
        });
        add("history never fabricates runtime or current project", async () =>
        {
            using var fixture = new Fixture(); fixture.Insert("1", preview: "保存preview");
            var chat = (await Read(fixture)).Chats.Single();
            Program.Equal(RuntimeState.Unknown, chat.State); Program.Check(chat.StateObservedAt is null); Program.Check(chat.Project is null);
            Program.Equal("保存preview", chat.Summary); Program.Equal(DateTimeOffset.FromUnixTimeMilliseconds(Stamp), chat.UpdatedAt);
        });
        add("history reads saved reasoning effort across pages and refreshes without guessing missing values", async () =>
        {
            using var fixture = new Fixture();
            foreach (string id in new[] { "low", "ultra", "future", "empty", "blank", "null", "changed-type" }) fixture.Insert(id);
            fixture.Execute("ALTER TABLE threads ADD COLUMN reasoning_effort; "
                + "UPDATE threads SET reasoning_effort='low' WHERE id='low'; "
                + "UPDATE threads SET reasoning_effort='ultra' WHERE id='ultra'; "
                + "UPDATE threads SET reasoning_effort='future-effort' WHERE id='future'; "
                + "UPDATE threads SET reasoning_effort='' WHERE id='empty'; "
                + "UPDATE threads SET reasoning_effort='   ' WHERE id='blank'; "
                + "UPDATE threads SET reasoning_effort=42 WHERE id='changed-type';");
            var provider = new SqliteHistoryProvider(fixture.Root);
            var chats = new Dictionary<string, ChatRecord>(); string? cursor = null;
            do
            {
                var page = await provider.ReadPageAsync(new HistoryQuery(PageSize: 2, Cursor: cursor), CancellationToken.None);
                foreach (var chat in page.Chats) chats.Add(chat.Id, chat);
                cursor = page.NextCursor;
            } while (cursor is not null);
            Program.Equal(7, chats.Count);
            Program.Equal("low", chats["low"].ReasoningEffort);
            Program.Equal("ultra", chats["ultra"].ReasoningEffort);
            Program.Equal("future-effort", chats["future"].ReasoningEffort);
            foreach (string id in new[] { "empty", "blank", "null", "changed-type" }) Program.Check(chats[id].ReasoningEffort is null);
            Program.Check(chats.Values.All(chat => chat.State == RuntimeState.Unknown && chat.StateObservedAt is null));
            fixture.Execute("UPDATE threads SET reasoning_effort='high' WHERE id='low'; UPDATE threads SET reasoning_effort=NULL WHERE id='ultra';");
            var refreshed = (await provider.ReadPageAsync(new(), CancellationToken.None)).Chats.ToDictionary(chat => chat.Id);
            Program.Equal("high", refreshed["low"].ReasoningEffort); Program.Check(refreshed["ultra"].ReasoningEffort is null);
        });
        add("history reads saved models across pages and refreshes without substituting the provider", async () =>
        {
            using var fixture = new Fixture();
            foreach (string id in new[] { "known", "future", "padded", "empty", "blank", "null", "number", "blob" }) fixture.Insert(id);
            fixture.Execute("ALTER TABLE threads ADD COLUMN model_provider TEXT; UPDATE threads SET model_provider='openai';");
            Program.Check((await Read(fixture)).Chats.All(chat => chat.Model is null));
            fixture.Execute("ALTER TABLE threads ADD COLUMN model; "
                + "UPDATE threads SET model='gpt-6-astra' WHERE id='known'; "
                + "UPDATE threads SET model='future-model' WHERE id='future'; "
                + "UPDATE threads SET model='  custom-model  ' WHERE id='padded'; "
                + "UPDATE threads SET model='' WHERE id='empty'; "
                + "UPDATE threads SET model='   ' WHERE id='blank'; "
                + "UPDATE threads SET model=42 WHERE id='number'; "
                + "UPDATE threads SET model=X'4142' WHERE id='blob';");
            var provider = new SqliteHistoryProvider(fixture.Root);
            var chats = new Dictionary<string, ChatRecord>(); string? cursor = null;
            do
            {
                var page = await provider.ReadPageAsync(new HistoryQuery(PageSize: 2, Cursor: cursor), CancellationToken.None);
                foreach (var chat in page.Chats) chats.Add(chat.Id, chat);
                cursor = page.NextCursor;
            } while (cursor is not null);
            Program.Equal(8, chats.Count);
            Program.Equal("gpt-6-astra", chats["known"].Model);
            Program.Equal("future-model", chats["future"].Model);
            Program.Equal("custom-model", chats["padded"].Model);
            foreach (string id in new[] { "empty", "blank", "null", "number", "blob" }) Program.Check(chats[id].Model is null);
            Program.Check(chats.Values.All(chat => chat.State == RuntimeState.Unknown && chat.StateObservedAt is null));
            fixture.Execute("UPDATE threads SET model='gpt-6.2-sol' WHERE id='known'; UPDATE threads SET model=NULL WHERE id='future';");
            var refreshed = (await provider.ReadPageAsync(new(), CancellationToken.None)).Chats.ToDictionary(chat => chat.Id);
            Program.Equal("gpt-6.2-sol", refreshed["known"].Model); Program.Check(refreshed["future"].Model is null);
        });
        add("saved project names require exact normalized Windows folder matches", async () =>
        {
            using var fixture = new Fixture(); fixture.Execute(ProjectSchema);
            fixture.AddProject("project-1", "フォルダー名とは異なる保存名", @"C:\Work\Project");
            fixture.Insert("extended", cwd: @"\\?\C:\Work\Project");
            fixture.Insert("case-slash", cwd: "c:/work/project/");
            fixture.Insert("duplicate-separator", cwd: @"C:\\Work\\Project\\");
            fixture.Insert("dot-segments", cwd: @"C:\Work\other\..\Project\.");
            var chats = (await Read(fixture)).Chats;
            Program.Equal(4, chats.Count);
            foreach (var chat in chats)
            {
                Program.Equal("フォルダー名とは異なる保存名", chat.ProjectReferenceName);
                Program.Check(chat.Project is null, "Saved folder names must not become current membership");
                Program.Equal(RuntimeState.Unknown, chat.State);
            }
        });
        add("saved project references normalize extended UNC and volume roots without accessing folders", async () =>
        {
            using var fixture = new Fixture(); fixture.Execute(ProjectSchema);
            fixture.AddProject("unc", "UNC保存名", @"\\server\share\資料\");
            fixture.AddProject("volume", "ボリューム保存名", @"Z:\");
            fixture.AddProject("share", "共有ルート保存名", @"\\server\root-share\");
            fixture.Insert("unc", cwd: @"\\?\UNC\SERVER\SHARE\資料");
            fixture.Insert("volume", cwd: "z:/");
            fixture.Insert("share", cwd: @"\\server\root-share");
            var chats = (await Read(fixture)).Chats.ToDictionary(chat => chat.Id);
            Program.Equal("UNC保存名", chats["unc"].ProjectReferenceName);
            Program.Equal("ボリューム保存名", chats["volume"].ProjectReferenceName);
            Program.Equal("共有ルート保存名", chats["share"].ProjectReferenceName);
        });
        add("saved project root duplicates are unique by project ID not by name", async () =>
        {
            using var fixture = new Fixture(); fixture.Execute(ProjectSchema);
            fixture.AddProject("same-project", "保存名", @"C:\unique", "c:/UNIQUE/");
            fixture.AddProject("different-a", "同じ保存名", @"C:\ambiguous");
            fixture.AddProject("different-b", "同じ保存名", "c:/AMBIGUOUS");
            fixture.Insert("unique", cwd: @"C:\unique"); fixture.Insert("ambiguous", cwd: @"C:\ambiguous");
            var chats = (await Read(fixture)).Chats.ToDictionary(chat => chat.Id);
            Program.Equal("保存名", chats["unique"].ProjectReferenceName);
            Program.Check(chats["ambiguous"].ProjectReferenceName is null);
        });
        add("saved project references reject orphan and conflicting project mappings", async () =>
        {
            using var fixture = new Fixture(); fixture.Execute(ProjectSchema);
            fixture.AddProject("known", "Known", @"C:\shared");
            fixture.Execute("INSERT INTO project_roots VALUES('missing-project','C:\\shared');");
            fixture.AddProject("conflicting", "First name", @"C:\conflicting");
            fixture.Execute("INSERT INTO projects VALUES('conflicting','Second name');");
            fixture.AddProject("empty-name", "   ", @"C:\empty");
            fixture.Insert("orphan", cwd: @"C:\shared");
            fixture.Insert("conflict", cwd: @"C:\conflicting");
            fixture.Insert("empty", cwd: @"C:\empty");
            Program.Check((await Read(fixture)).Chats.All(chat => chat.ProjectReferenceName is null));
        });
        add("saved project matching never guesses parent folders or current project IDs", async () =>
        {
            using var fixture = new Fixture(); fixture.Execute(ProjectSchema);
            fixture.AddProject("stored-project", "保存名", @"C:\work\project");
            fixture.Insert("child", cwd: @"C:\work\project\child");
            fixture.Insert("prefix-sibling", cwd: @"C:\work\project-extra");
            fixture.Insert("unrelated", cwd: @"C:\unrelated");
            fixture.Execute("ALTER TABLE threads ADD COLUMN project_id TEXT; UPDATE threads SET project_id='stored-project';");
            var chats = (await Read(fixture)).Chats;
            Program.Equal(3, chats.Count);
            Program.Check(chats.All(chat => chat.ProjectReferenceName is null && chat.Project is null));
        });
        add("saved project matching rejects relative malformed and device paths on both sides", async () =>
        {
            using var fixture = new Fixture(); fixture.Execute(ProjectSchema);
            string[] invalid = ["relative", @"C:relative", @"\rooted-only", @"\\server", @"\\.\C:\work", @"C:\work:stream",
                @"C:\work\bad*name", @"C:\work\bad?name", "C:\\work\\bad\0name", @"C:\work\CON", @"C:\work\AUX.txt",
                "C:\\work\\trailing ", @"C:\work\trailing.", @"C:\..\above-root", @"\\server\share\..\above-share"];
            for (int i = 0; i < invalid.Length; i++)
            {
                // SQLite's C-string input cannot contain a literal NUL; insert that one via SQL char().
                if (invalid[i].Contains('\0'))
                {
                    fixture.AddProject("null-byte", "Invalid", @"C:\work\valid");
                    fixture.Insert("invalid-null", cwd: @"C:\work\valid");
                    fixture.Execute("UPDATE project_roots SET path='C:\\work\\bad'||char(0)||'name' WHERE project_id='null-byte'; UPDATE threads SET cwd='C:\\work\\bad'||char(0)||'name' WHERE id='invalid-null';");
                }
                else
                {
                    fixture.AddProject("invalid-" + i, "Invalid", invalid[i]);
                    fixture.Insert("invalid-" + i, cwd: invalid[i]);
                }
            }
            Program.Check((await Read(fixture)).Chats.All(chat => chat.ProjectReferenceName is null));
        });
        add("optional project tables and columns may be absent without losing history", async () =>
        {
            string[] optionalSchemas = ["", "CREATE TABLE projects(id TEXT,name TEXT);", "CREATE TABLE project_roots(project_id TEXT,path TEXT);",
                "CREATE TABLE projects(id TEXT); CREATE TABLE project_roots(project_id TEXT,path TEXT);",
                "CREATE TABLE projects(id TEXT,name TEXT); CREATE TABLE project_roots(project_id TEXT);",
                "CREATE VIEW projects AS SELECT id,name FROM missing_future_table; CREATE TABLE project_roots(project_id TEXT,path TEXT);"];
            foreach (string optionalSchema in optionalSchemas)
            {
                using var fixture = new Fixture(); fixture.Insert("history", cwd: @"C:\work");
                if (optionalSchema.Length > 0) fixture.Execute(optionalSchema);
                var chat = (await Read(fixture)).Chats.Single();
                Program.Equal("history", chat.Id); Program.Check(chat.ProjectReferenceName is null);
            }
        });
        add("saved project references reload optional metadata for each page", async () =>
        {
            using var fixture = new Fixture(); fixture.Execute(ProjectSchema);
            fixture.AddProject("project", "Before rename", @"C:\work");
            fixture.Insert("a", cwd: @"C:\work"); fixture.Insert("b", cwd: @"C:\work");
            var provider = new SqliteHistoryProvider(fixture.Root);
            var first = await provider.ReadPageAsync(new HistoryQuery(PageSize: 1), CancellationToken.None);
            Program.Equal("Before rename", first.Chats.Single().ProjectReferenceName);
            fixture.Execute("UPDATE projects SET name='After rename';");
            var second = await provider.ReadPageAsync(new HistoryQuery(PageSize: 1, Cursor: first.NextCursor), CancellationToken.None);
            Program.Equal("After rename", second.Chats.Single().ProjectReferenceName);
            Program.Check(first.Chats.Single().Id != second.Chats.Single().Id);
        });
        add("history SQL search is parameterized and literal wildcards are escaped", async () =>
        {
            using var fixture = new Fixture(); fixture.Insert("1", name: "100%_name", cwd: @"C:\work\100%_folder"); fixture.Insert("2", name: "100ABname");
            foreach (var search in new[] { "%_", @"C:\work", "100%" })
                Program.Equal(1, (await Read(fixture, new HistoryQuery(Search: search))).Chats.Count);
            Program.Equal(0, (await Read(fixture, new HistoryQuery(Search: "' OR 1=1 --"))).Chats.Count);
        });
        add("history search finds title preview and working folder across DB", async () =>
        {
            using var fixture = new Fixture(); fixture.Insert("1", name: "日本語タイトル", preview: "説明だけ", cwd: @"C:\separate-folder");
            foreach (var search in new[] { "日本語", "説明", "separate-folder" })
                Program.Equal(1, (await Read(fixture, new HistoryQuery(Search: search))).Chats.Count);
        });
        add("history archive filters are independent and explicit", async () =>
        {
            using var fixture = new Fixture(); fixture.Insert("current"); fixture.Insert("archived", archived: true);
            Program.Equal("current", (await Read(fixture)).Chats.Single().Id);
            Program.Equal("archived", (await Read(fixture, new HistoryQuery(Archive: ArchiveFilter.Archived))).Chats.Single().Id);
            Program.Equal(2, (await Read(fixture, new HistoryQuery(Archive: ArchiveFilter.All))).Chats.Count);
        });
        add("history recognizes explicit subagents and guardian reviews", async () =>
        {
            using var fixture = new Fixture(); fixture.Insert("parent");
            fixture.Insert("child-json", source: "{\"subagent\":{\"thread_spawn\":{\"parent_thread_id\":\"parent\"}}}");
            fixture.Insert("child-kind", threadSource: "subagent"); fixture.Insert("guardian", threadSource: "guardian_review");
            fixture.Insert("child-path", agentPath: "/root/worker");
            Program.Equal("parent", (await Read(fixture)).Chats.Single().Id);
            var all = (await Read(fixture, new HistoryQuery(IncludeSubagents: true))).Chats;
            Program.Equal(5, all.Count); Program.Equal(4, all.Count(c => c.IsSubagent));
            Program.Equal("parent", all.Single(c => c.Id == "child-json").ParentId);
        });
        add("spawn edges identify parent relationships and deduplicate rows", async () =>
        {
            using var fixture = new Fixture(); fixture.Insert("parent"); fixture.Insert("child");
            fixture.Execute("CREATE TABLE thread_spawn_edges(parent_thread_id TEXT,child_thread_id TEXT); INSERT INTO thread_spawn_edges VALUES('parent','child'),('parent','child');");
            Program.Equal("parent", (await Read(fixture)).Chats.Single().Id);
            var all = (await Read(fixture, new HistoryQuery(IncludeSubagents: true))).Chats;
            Program.Equal(2, all.Count); Program.Check(all.Single(c => c.Id == "child").IsSubagent);
            Program.Equal("parent", all.Single(c => c.Id == "child").ParentId);
        });
        add("history cursor rejects query changes and malformed encoding", async () =>
        {
            using var fixture = new Fixture(); fixture.Insert("1"); fixture.Insert("2");
            var page = await Read(fixture, new HistoryQuery(PageSize: 1)); Program.Check(page.NextCursor is not null);
            foreach (var query in new[] { new HistoryQuery(Search: "changed", Cursor: page.NextCursor), new HistoryQuery(Archive: ArchiveFilter.Archived, Cursor: page.NextCursor), new HistoryQuery(IncludeSubagents: true, Cursor: page.NextCursor), new HistoryQuery(Cursor: "not-base64") })
                await Program.Throws<IntegrationException>(() => Read(fixture, query));
        });
        add("history discovers newer compatible database between refreshes", async () =>
        {
            using var fixture = new Fixture(); fixture.Insert("old");
            var provider = new SqliteHistoryProvider(fixture.Root); Program.Equal("old", (await provider.ReadPageAsync(new(), CancellationToken.None)).Chats.Single().Id);
            fixture.Execute("state_27.sqlite", Schema); fixture.Execute("state_27.sqlite", InsertSql("new"));
            Program.Equal("new", (await provider.ReadPageAsync(new(), CancellationToken.None)).Chats.Single().Id);
        });
        add("history cursor refuses to mix different schema-version databases", async () =>
        {
            using var fixture = new Fixture(); fixture.Insert("old1"); fixture.Insert("old2");
            var first = await Read(fixture, new HistoryQuery(PageSize: 1));
            fixture.Execute("state_27.sqlite", Schema); fixture.Execute("state_27.sqlite", InsertSql("new"));
            await Program.Throws<IntegrationException>(() => Read(fixture, new HistoryQuery(Cursor: first.NextCursor)));
        });
        add("history falls back past incompatible future schema and reports unsupported-only schema", async () =>
        {
            using var fixture = new Fixture(); fixture.Insert("compatible"); fixture.Execute("state_99.sqlite", "CREATE TABLE changed (id TEXT);");
            Program.Equal("compatible", (await Read(fixture)).Chats.Single().Id);
            using var unsupported = new Fixture("CREATE TABLE changed(id TEXT);");
            await Program.Throws<IntegrationException>(() => Read(unsupported));
        });
        add("legacy schema without name preview or millisecond timestamp is supported", async () =>
        {
            using var fixture = new Fixture("CREATE TABLE threads(id TEXT,title TEXT,cwd TEXT,source TEXT,archived INTEGER,updated_at INTEGER); INSERT INTO threads VALUES('legacy','Legacy title','folder','vscode',0,1796612400);");
            var chat = (await Read(fixture)).Chats.Single(); Program.Equal("Legacy title", chat.Title); Program.Equal("", chat.Summary);
            Program.Equal(DateTimeOffset.FromUnixTimeMilliseconds(Stamp), chat.UpdatedAt);
            Program.Check(chat.ReasoningEffort is null);
            Program.Check(chat.Model is null);
        });
        add("history schema with milliseconds only is supported", async () =>
        {
            using var fixture = new Fixture("CREATE TABLE threads(id TEXT,title TEXT,cwd TEXT,source TEXT,archived INTEGER,updated_at_ms INTEGER); INSERT INTO threads VALUES('ms','Title','folder','vscode',0,1796612400000);");
            Program.Equal(DateTimeOffset.FromUnixTimeMilliseconds(Stamp), (await Read(fixture)).Chats.Single().UpdatedAt);
        });
        add("history malformed optional metadata does not crash or invent status", async () =>
        {
            using var fixture = new Fixture(); fixture.Insert("1", source: "{malformed-json");
            var chat = (await Read(fixture)).Chats.Single(); Program.Check(!chat.IsSubagent); Program.Equal(RuntimeState.Unknown, chat.State);
        });
        add("history timestamp format change reports incompatibility", async () =>
        {
            using var fixture = new Fixture(); fixture.Insert("1"); fixture.Execute("UPDATE threads SET updated_at_ms='not-a-timestamp';");
            await Program.Throws<IntegrationException>(() => Read(fixture));
        });
        add("history reads leave database bytes and directory contents unchanged", async () =>
        {
            using var fixture = new Fixture(); fixture.Insert("1", cwd: @"C:\work"); fixture.Execute(ProjectSchema);
            fixture.AddProject("project", "保存名", @"C:\work"); var path = Path.Combine(fixture.Root, "state_5.sqlite");
            var before = SHA256.HashData(File.ReadAllBytes(path)); var files = Directory.GetFiles(fixture.Root).Order().ToArray();
            File.SetAttributes(path, FileAttributes.ReadOnly);
            try
            {
                var page = await Read(fixture); Program.Equal(1, page.Chats.Count); Program.Equal("保存名", page.Chats.Single().ProjectReferenceName);
                var selected = await Read(fixture, new HistoryQuery(ThreadIds: ["1"]));
                Program.Equal(page.Chats.Single(), selected.Chats.Single());
                Program.Check(before.SequenceEqual(SHA256.HashData(File.ReadAllBytes(path))));
                Program.Check(files.SequenceEqual(Directory.GetFiles(fixture.Root).Order()));
            }
            finally { File.SetAttributes(path, FileAttributes.Normal); }
        });
        add("history cancellation and invalid page sizes fail predictably", async () =>
        {
            using var fixture = new Fixture(); fixture.Insert("1");
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            await Program.Throws<OperationCanceledException>(() => new SqliteHistoryProvider(fixture.Root).ReadPageAsync(new(), cancelled.Token));
            foreach (var size in new[] { 0, -1, 501 }) await Program.Throws<IntegrationException>(() => Read(fixture, new HistoryQuery(PageSize: size)));
        });
        add("history sees committed WAL rows without altering database or WAL", async () =>
        {
            using var fixture = new Fixture();
            using var writer = fixture.Hold("PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; " + InsertSql("wal-only"));
            var database = Path.Combine(fixture.Root, "state_5.sqlite"); var wal = database + "-wal";
            Program.Check(File.Exists(wal), "fixture did not create an active WAL");
            var dbBefore = SharedHash(database); var walBefore = SharedHash(wal);
            Program.Equal("wal-only", (await Read(fixture)).Chats.Single().Id);
            Program.Check(dbBefore.SequenceEqual(SharedHash(database)));
            Program.Check(walBefore.SequenceEqual(SharedHash(wal)));
        });
        add("locked database fails within busy timeout without hanging", async () =>
        {
            using var fixture = new Fixture(); fixture.Insert("1");
            using var writer = fixture.Hold("BEGIN EXCLUSIVE;"); var watch = System.Diagnostics.Stopwatch.StartNew();
            await Program.Throws<IntegrationException>(() => Read(fixture));
            Program.Check(watch.Elapsed < TimeSpan.FromSeconds(4), "SQLite busy timeout did not bound the read");
        });
        add("missing history does not create a database", async () =>
        {
            using var fixture = new Fixture(); var missing = Path.Combine(fixture.Root, "absent");
            await Program.Throws<IntegrationException>(() => new SqliteHistoryProvider(missing).ReadPageAsync(new(), CancellationToken.None));
            Program.Check(!Directory.Exists(missing));
        });
    }

    private static Task<HistoryPage> Read(Fixture fixture, HistoryQuery? query = null) => new SqliteHistoryProvider(fixture.Root).ReadPageAsync(query ?? new(), CancellationToken.None);
    private static byte[] SharedHash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return SHA256.HashData(stream);
    }
    private static string Quote(string? value) => value is null ? "NULL" : "'" + value.Replace("'", "''") + "'";
    private static string InsertSql(string id, string title = "title", string? name = null, string preview = "preview", string cwd = "folder", string source = "vscode", bool archived = false, long updated = Stamp, string threadSource = "user", string agentPath = "/root")
        => $"INSERT INTO threads VALUES({Quote(id)},{Quote(title)},{Quote(cwd)},{Quote(source)},{(archived ? 1 : 0)},{updated / 1000},{updated},{Quote(name)},{Quote(preview)},{Quote(threadSource)},{Quote(agentPath)},NULL);";

    // This write-capable fixture utility is confined to a newly created directory under the OS temp folder.
    // Production code never exposes it; no real Codex path or real conversation is passed to it.
    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "SaruCodex.Tests-" + Guid.NewGuid().ToString("N"));
        public Fixture(string schema = Schema) { Directory.CreateDirectory(Root); Execute(schema); }
        public void Insert(string id, string title = "title", string? name = null, string preview = "preview", string cwd = "folder", string source = "vscode", bool archived = false, long updated = Stamp, string threadSource = "user", string agentPath = "/root")
            => Execute(InsertSql(id, title, name, preview, cwd, source, archived, updated, threadSource, agentPath));
        public void AddProject(string id, string name, params string[] roots)
        {
            Execute($"INSERT INTO projects VALUES({Quote(id)},{Quote(name)});");
            foreach (string root in roots) Execute($"INSERT INTO project_roots VALUES({Quote(id)},{Quote(root)});");
        }
        public void Execute(string sql) => Execute("state_5.sqlite", sql);
        public void Execute(string name, string sql)
        {
            var result = sqlite3_open_v2(Path.Combine(Root, name), out var db, 2 | 4, IntPtr.Zero);
            if (result != 0) throw new InvalidOperationException("Fixture database open failed");
            try
            {
                result = sqlite3_exec(db, sql, IntPtr.Zero, IntPtr.Zero, out var error);
                if (error != IntPtr.Zero) sqlite3_free(error);
                if (result != 0) throw new InvalidOperationException("Fixture SQL failed: " + result);
            }
            finally { sqlite3_close(db); }
        }
        public IDisposable Hold(string sql)
        {
            int result = sqlite3_open_v2(Path.Combine(Root, "state_5.sqlite"), out var db, 2 | 4, IntPtr.Zero);
            if (result != 0) throw new InvalidOperationException("Fixture writer open failed");
            result = sqlite3_exec(db, sql, IntPtr.Zero, IntPtr.Zero, out var error);
            if (error != IntPtr.Zero) sqlite3_free(error);
            if (result != 0) { sqlite3_close(db); throw new InvalidOperationException("Fixture writer SQL failed"); }
            return new HeldWriter(db);
        }
        private sealed class HeldWriter(IntPtr database) : IDisposable
        { public void Dispose() => sqlite3_close(database); }
        public void Dispose()
        {
            var full = Path.GetFullPath(Root); var temp = Path.GetFullPath(Path.GetTempPath());
            if (!full.StartsWith(temp, StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(full).StartsWith("SaruCodex.Tests-", StringComparison.Ordinal))
                throw new InvalidOperationException("Unsafe fixture cleanup path");
            Directory.Delete(full, true);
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
