using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using SaruCodex.App;
using SaruCodex.Core;

namespace SaruCodex.App.Tests;

/// <summary>
/// Real WPF DataGrid behavior on an STA thread. No Application/MainWindow is created,
/// no visible window is opened, and no user settings, Codex data, or network is accessed.
/// </summary>
internal static class Program
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-07T12:00:00+09:00");
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(90);
    private static readonly List<(string Name, Action Run)> Tests = [];

    [STAThread]
    public static int Main()
    {
        RegisterTests();
        int failures = 0;
        foreach (var (name, run) in Tests)
        {
            try { run(); Console.WriteLine($"PASS {name}"); }
            catch (Exception ex) { failures++; Console.WriteLine($"FAIL {name}: {ex.GetType().Name}: {ex.Message}"); }
        }
        Console.WriteLine($"{Tests.Count - failures}/{Tests.Count} WPF tests passed");
        return failures == 0 ? 0 : 1;
    }

    private static void RegisterTests()
    {
        MessagePreviewTests.Register(Test);
        Test("selection and sorting retain the source and account when raw chat IDs collide", () =>
        {
            var fixture = new GridFixture(); var codex = Row("same-id", "Codex");
            var web = Row("same-id", "Web") with { Record = codex.Record with { Title = "Web", Source = ChatSource.ChatGpt, AccountScope = "a" } };
            var other = web with { Record = web.Record with { AccountScope = "b" } };
            fixture.Controller.SetRows([codex, web, other]); fixture.Grid.SelectedItem = web;
            fixture.Grid.ClickHeader(fixture.Title);
            var refreshed = web with { Record = web.Record with { Title = "Changed" } };
            fixture.Controller.SetRows([other, refreshed, codex]);
            Check(ReferenceEquals(refreshed, fixture.Grid.SelectedItem));
            fixture.Controller.SetRows([other, codex]); Check(fixture.Grid.SelectedItem is null);
        });
        Test("Codex legacy pins and ChatGPT account pins round-trip independently", () =>
        {
            using var fixture = new SettingsFixture();
            var codex = Row("same-id", "Codex").Record;
            var web = codex with { Source = ChatSource.ChatGpt, AccountScope = "a" };
            var other = web with { AccountScope = "b" };
            File.WriteAllText(fixture.Path, """{"PinnedThreadIds":["same-id"]}""");
            var settings = AppSettings.Load(fixture.Path);
            Check(settings.IsPinned(codex)); Check(!settings.IsPinned(web)); Check(!settings.IsPinned(other));
            settings.SetPinned(web, true); settings.ChatGptAccountScope = "a"; Check(settings.Save(fixture.Path));
            var restored = AppSettings.Load(fixture.Path);
            Check(restored.IsPinned(codex)); Check(restored.IsPinned(web)); Check(!restored.IsPinned(other));
            Sequence(["same-id"], restored.GetPinnedIds(ChatSource.ChatGpt, "a").ToArray());
            Equal(0, restored.GetPinnedIds(ChatSource.ChatGpt, "b").Count);
            restored.SetPinned(codex, false); Check(restored.IsPinned(web));
            restored.SetPinned(other, true); restored.SetPinned(web, false);
            Check(restored.IsPinned(other)); Check(!restored.IsPinned(web)); Check(restored.Save(fixture.Path));
            Check(AppSettings.Load(fixture.Path).IsPinned(other));
        });
        Test("source labels distinguish stale cache while unknown Web fields are not guessed", () =>
        {
            var web = new ChatRow(Row("id", "Web").Record with { Source = ChatSource.ChatGpt, AccountScope = "a", Project = "project-id", ReasoningEffort = "high" }, false);
            Equal("ChatGPT", web.SourceLabel); Equal("ChatGPT Web", web.ProjectReference); Equal("—", web.Location);
            Equal("ChatGPT（前回）", (web with { Stale = true }).SourceLabel);
            Equal("Codex", Row("id", "Codex").SourceLabel);
            Check(web.ProjectReferenceTooltip.Contains("取得していません"));
            Equal("未取得", web.ReasoningEffort); Check(web.ReasoningEffortTooltip.Contains("取得していません"));
            var codex = Row("id", "Codex");
            foreach (var value in new string?[] { null, "", " \t" })
                Equal("未取得", (codex with { Record = codex.Record with { ReasoningEffort = value } }).ReasoningEffort);
            foreach (var value in new[] { "low", "high", "ultra", "future-effort" })
            {
                var saved = codex with { Record = codex.Record with { ReasoningEffort = value } };
                Equal(value, saved.ReasoningEffort); Check(saved.ReasoningEffortTooltip.Contains("現在実行中の設定を保証しません"));
                Check((saved with { Stale = true }).ReasoningEffortTooltip.Contains("前回取得した値"));
            }
        });
        Test("saved model labels preserve names and distinguish unavailable Web metadata and stale values", () =>
        {
            var codex = Row("id", "Codex");
            foreach (var value in new string?[] { null, "", " \t" })
            {
                var missing = codex with { Record = codex.Record with { Model = value } };
                Equal("未取得", missing.Model); Check(missing.ModelTooltip.Contains("取得できません"));
            }
            foreach (var value in new[] { "gpt-6-astra", "gpt-6.2-sol", "future-model" })
            {
                var saved = codex with { Record = codex.Record with { Model = value } };
                Equal(value, saved.Model); Check(saved.ModelTooltip.Contains("現在実行中のモデルを保証しません"));
                Check((saved with { Stale = true }).ModelTooltip.Contains("前回取得した値"));
            }
            var web = codex with { Record = codex.Record with { Source = ChatSource.ChatGpt, AccountScope = "a", Model = "do-not-display" } };
            Equal("未取得", web.Model); Check(web.ModelTooltip.Contains("取得していません"));
        });
        Test("history filter ComboBox maps display positions through SelectedValue rather than enum ordinals", () =>
        {
            var combo = HistoryFilterCombo();
            Equal(3, combo.Items.Count);
            var expected = new[] { ViewFilter.All, ViewFilter.Recent, ViewFilter.Archived };
            for (int index = 0; index < expected.Length; index++)
            {
                combo.SelectedIndex = index;
                Equal(expected[index], (ViewFilter)combo.SelectedValue);
                var choice = (HistoryFilterChoice)combo.SelectedItem;
                Equal(expected[index], choice.Value); Check(!string.IsNullOrWhiteSpace(choice.Label));
            }
        });
        Test("history ComboBox selections filter recent old and archived records by their explicit values", () =>
        {
            var combo = HistoryFilterCombo();
            var records = new[]
            {
                Row("old-current", "Old").Record with { UpdatedAt = Now.AddDays(-8) },
                Row("recent-current", "Recent").Record,
                Row("old-archived", "Old archived").Record with { UpdatedAt = Now.AddDays(-8), Archived = true },
                Row("recent-archived", "Recent archived").Record with { Archived = true }
            };
            var expected = new[]
            {
                new[] { "old-current", "recent-current" },
                new[] { "recent-current" },
                new[] { "old-archived", "recent-archived" }
            };
            for (int index = 0; index < expected.Length; index++)
            {
                combo.SelectedIndex = index;
                var filter = (ViewFilter)combo.SelectedValue;
                Sequence(expected[index], records.Where(record => ChatMerge.Matches(record, "", filter, false, Now)).Select(record => record.Id).ToArray());
            }
        });
        Test("default sort uses UpdatedAt descending with exactly one header arrow", () =>
        {
            var fixture = new GridFixture();
            fixture.Controller.SetRows([Row("old", "Z", minute: -30), Row("new", "A", minute: 5), Row("middle", "M", minute: -1)]);
            Sequence(["new", "middle", "old"], fixture.Ids);
            fixture.AssertArrow(ChatGridController.UpdatedMember, ListSortDirection.Descending);
        });
        Test("header Sorting event switches title direction and clears previous arrow", () =>
        {
            var fixture = new GridFixture();
            fixture.Controller.SetRows([Row("z", "Zulu"), Row("a", "Alpha"), Row("m", "Mike")]);
            Check(fixture.Grid.ClickHeader(fixture.Title), "controller must handle native Sorting event");
            Sequence(["a", "m", "z"], fixture.Ids); fixture.AssertArrow("Title", ListSortDirection.Ascending);
            Check(fixture.Grid.ClickHeader(fixture.Title));
            Sequence(["z", "m", "a"], fixture.Ids); fixture.AssertArrow("Title", ListSortDirection.Descending);
        });
        Test("title sort and selected technical ID survive replacement rows", () =>
        {
            var fixture = new GridFixture(); var selected = Row("selected", "Mike");
            fixture.Controller.SetRows([Row("z", "Zulu"), selected, Row("a", "Alpha")]);
            fixture.Grid.ClickHeader(fixture.Title); fixture.Grid.SelectedItem = selected;
            var replacement = Row("selected", "Bravo", minute: 20);
            fixture.Controller.SetRows([replacement, Row("z", "Zulu", minute: 30), Row("a", "Alpha", minute: -10)]);
            Sequence(["a", "selected", "z"], fixture.Ids);
            Check(ReferenceEquals(replacement, fixture.Grid.SelectedItem), "selection must use replacement instance with same ID");
            fixture.AssertArrow("Title", ListSortDirection.Ascending);
        });
        Test("title sort and selection survive an appended history page", () =>
        {
            var fixture = new GridFixture(); var selected = Row("selected", "Mike"); var alpha = Row("a", "Alpha");
            fixture.Controller.SetRows([selected, alpha]); fixture.Grid.ClickHeader(fixture.Title); fixture.Grid.ClickHeader(fixture.Title);
            fixture.Grid.SelectedItem = selected;
            fixture.Controller.SetRows([selected, alpha, Row("z", "Zulu", minute: -500), Row("b", "Bravo", minute: 100)]);
            Sequence(["z", "selected", "b", "a"], fixture.Ids);
            Equal("selected", ((ChatRow)fixture.Grid.SelectedItem).Record.Id); fixture.AssertArrow("Title", ListSortDirection.Descending);
        });
        Test("project reference header sort survives refresh and additional rows", () =>
        {
            var fixture = new GridFixture(); var selected = Row("selected", "A title", project: "Beta");
            fixture.Controller.SetRows([selected, Row("a", "Z title", project: "Alpha")]);
            fixture.Grid.ClickHeader(fixture.Project); fixture.Grid.SelectedItem = selected;
            var replacement = Row("selected", "Changed title", project: "Gamma", minute: 100);
            fixture.Controller.SetRows([replacement, Row("a", "Z title", project: "Alpha"), Row("b", "B title", project: "Beta", minute: -100)]);
            Sequence(["a", "b", "selected"], fixture.Ids); Check(ReferenceEquals(replacement, fixture.Grid.SelectedItem));
            fixture.AssertArrow("ProjectReference", ListSortDirection.Ascending);
            fixture.Grid.ClickHeader(fixture.Project);
            Sequence(["selected", "b", "a"], fixture.Ids); fixture.AssertArrow("ProjectReference", ListSortDirection.Descending);
        });
        Test("equal primary values use stable ID order after paging and refresh", () =>
        {
            var fixture = new GridFixture();
            fixture.Controller.SetRows([Row("b", "same"), Row("a", "same")]);
            fixture.Grid.ClickHeader(fixture.Title); Sequence(["a", "b"], fixture.Ids);
            fixture.Controller.SetRows([Row("c", "same"), Row("b", "same"), Row("a", "same")]);
            Sequence(["a", "b", "c"], fixture.Ids);
        });
        Test("search arrows select displayed boundaries and align the title cell under pinning and sorting", () =>
        {
            var fixture = new GridFixture(reverseColumns: true);
            var alpha = Row("a", "Alpha");
            fixture.Controller.SetRows([
                alpha, Row("pinned-z", "Zulu") with { IsPinned = true },
                Row("y", "Yankee"), Row("pinned-b", "Bravo") with { IsPinned = true }
            ]);
            fixture.Grid.ClickHeader(fixture.Title); fixture.Layout();
            fixture.Grid.SelectedItem = alpha;
            fixture.Grid.CurrentCell = new DataGridCellInfo(alpha, fixture.Project);
            fixture.Controller.RequestSearchNavigation(last: false);
            Check(ReferenceEquals(alpha, fixture.Grid.SelectedItem));
            fixture.Controller.CompleteSearchNavigation(searchHasFocus: true);
            fixture.AssertCurrentTitleRow("pinned-b");
            fixture.Controller.RequestSearchNavigation(last: true);
            fixture.Controller.CompleteSearchNavigation(searchHasFocus: true);
            fixture.AssertCurrentTitleRow("y");
            fixture.Grid.ClickHeader(fixture.Title);
            fixture.Controller.RequestSearchNavigation(last: false);
            fixture.Controller.CompleteSearchNavigation(searchHasFocus: true);
            fixture.AssertCurrentTitleRow("pinned-z");
        });
        Test("search arrows wait for replacement results and consume only the latest pending direction", () =>
        {
            var fixture = new GridFixture(); var old = Row("old", "Previous search");
            fixture.Controller.SetRows([old]); fixture.Grid.SelectedItem = old;
            fixture.Grid.CurrentCell = new DataGridCellInfo(old, fixture.Project);
            fixture.Controller.RequestSearchNavigation(last: false);
            fixture.Controller.RequestSearchNavigation(last: true);
            Check(ReferenceEquals(old, fixture.Grid.SelectedItem));
            Check(ReferenceEquals(fixture.Project, fixture.Grid.CurrentCell.Column));
            var alpha = Row("new-a", "Alpha");
            fixture.Controller.SetRows([Row("new-z", "Zulu"), alpha, Row("new-m", "Mike")]);
            fixture.Grid.ClickHeader(fixture.Title); fixture.Layout();
            fixture.Controller.CompleteSearchNavigation(searchHasFocus: true);
            fixture.AssertCurrentTitleRow("new-z");
            fixture.Grid.SelectedItem = alpha;
            fixture.Grid.CurrentCell = new DataGridCellInfo(alpha, fixture.Project);
            fixture.Controller.CompleteSearchNavigation(searchHasFocus: true);
            Check(ReferenceEquals(alpha, fixture.Grid.SelectedItem));
            Check(ReferenceEquals(fixture.Project, fixture.Grid.CurrentCell.Column));
        });
        Test("cancelled search arrows and loss of search focus cannot later steal row selection", () =>
        {
            var fixture = new GridFixture(); var selected = Row("selected", "Zulu");
            fixture.Controller.SetRows([selected, Row("first", "Alpha")]); fixture.Grid.ClickHeader(fixture.Title);
            fixture.Grid.SelectedItem = selected; fixture.Grid.CurrentCell = new DataGridCellInfo(selected, fixture.Project);
            fixture.Controller.RequestSearchNavigation(last: false);
            fixture.Controller.CancelSearchNavigation();
            fixture.Controller.CompleteSearchNavigation(searchHasFocus: true);
            Check(ReferenceEquals(selected, fixture.Grid.SelectedItem));
            Check(ReferenceEquals(fixture.Project, fixture.Grid.CurrentCell.Column));
            fixture.Controller.RequestSearchNavigation(last: false);
            fixture.Controller.CompleteSearchNavigation(searchHasFocus: false);
            fixture.Controller.CompleteSearchNavigation(searchHasFocus: true);
            Check(ReferenceEquals(selected, fixture.Grid.SelectedItem));
            Check(ReferenceEquals(fixture.Project, fixture.Grid.CurrentCell.Column));
        });
        Test("search arrows on empty results do not leave a pending selection for a later search", () =>
        {
            var fixture = new GridFixture(); fixture.Controller.SetRows([]);
            foreach (bool last in new[] { false, true })
            {
                fixture.Controller.RequestSearchNavigation(last);
                fixture.Controller.CompleteSearchNavigation(searchHasFocus: true);
                Check(fixture.Grid.SelectedItem is null); Check(!fixture.Grid.CurrentCell.IsValid);
            }
            fixture.Controller.SetRows([Row("later", "Later search")]);
            fixture.Controller.CompleteSearchNavigation(searchHasFocus: true);
            Check(fixture.Grid.SelectedItem is null);
        });
        Test("returning focus to the list retains the selected row and its replacement after refresh", () =>
        {
            var fixture = new GridFixture(reverseColumns: true); var selected = Row("selected", "Zulu");
            fixture.Controller.SetRows([selected, Row("first", "Alpha"), Row("middle", "Mike")]);
            fixture.Grid.ClickHeader(fixture.Title); fixture.Layout();
            fixture.Grid.SelectedItem = selected; fixture.Grid.CurrentCell = new DataGridCellInfo(selected, fixture.Project);
            Check(fixture.Controller.FocusSelectedRow()); fixture.AssertCurrentTitleRow("selected");
            Equal(2, fixture.Grid.SelectedIndex);
            var replacement = selected with { Record = selected.Record with { Title = "Bravo", UpdatedAt = Now.AddMinutes(10) } };
            fixture.Controller.SetRows([Row("middle", "Mike"), replacement, Row("first", "Alpha")]);
            fixture.Layout();
            Check(fixture.Controller.FocusSelectedRow()); fixture.AssertCurrentTitleRow("selected");
            Check(ReferenceEquals(replacement, fixture.Grid.SelectedItem)); Equal(1, fixture.Grid.SelectedIndex);
        });
        Test("returning focus without a selection uses the displayed first row and safely handles no results", () =>
        {
            var fixture = new GridFixture();
            Check(!fixture.Controller.FocusSelectedRow());
            Check(fixture.Grid.SelectedItem is null); Check(!fixture.Grid.CurrentCell.IsValid);
            fixture.Controller.SetRows([
                Row("newest", "Newest", minute: 100),
                Row("pinned", "Pinned", minute: -100) with { IsPinned = true }
            ]);
            fixture.Layout(); Check(fixture.Grid.SelectedItem is null);
            Check(fixture.Controller.FocusSelectedRow()); fixture.AssertCurrentTitleRow("pinned");
            Equal(0, fixture.Grid.SelectedIndex);
            fixture.Controller.SetRows([]);
            Check(!fixture.Controller.FocusSelectedRow()); Check(fixture.Grid.SelectedItem is null);
        });
        Test("saved reasoning effort sorting follows changed metadata after refresh without losing selection", () =>
        {
            var fixture = new GridFixture(); var first = Row("first", "A"); var second = Row("second", "B");
            first = first with { Record = first.Record with { ReasoningEffort = "low" } };
            second = second with { Record = second.Record with { ReasoningEffort = "high" } };
            fixture.Controller.SetRows([first, second]); fixture.Grid.ClickHeader(fixture.Columns["ReasoningEffort"]);
            Sequence(["second", "first"], fixture.Ids); fixture.Grid.SelectedItem = second;
            var refreshed = second with { Record = second.Record with { ReasoningEffort = "ultra" } };
            fixture.Controller.SetRows([first, refreshed]);
            Sequence(["first", "second"], fixture.Ids); Check(ReferenceEquals(refreshed, fixture.Grid.SelectedItem));
            fixture.AssertArrow("ReasoningEffort", ListSortDirection.Ascending);
            fixture.Grid.ClickHeader(fixture.Columns["ReasoningEffort"]);
            Sequence(["second", "first"], fixture.Ids); fixture.AssertArrow("ReasoningEffort", ListSortDirection.Descending);
        });
        Test("saved model sorting follows changed metadata after refresh without losing selection", () =>
        {
            var fixture = new GridFixture();
            var first = Row("first", "A") with { Record = Row("first", "A").Record with { Model = "model-z" } };
            var second = Row("second", "B") with { Record = Row("second", "B").Record with { Model = "model-a" } };
            fixture.Controller.SetRows([first, second]); fixture.Grid.ClickHeader(fixture.Columns["Model"]);
            Sequence(["second", "first"], fixture.Ids); fixture.Grid.SelectedItem = second;
            var refreshed = second with { Record = second.Record with { Model = "model-zz" } };
            fixture.Controller.SetRows([first, refreshed]);
            Sequence(["first", "second"], fixture.Ids); Check(ReferenceEquals(refreshed, fixture.Grid.SelectedItem));
            fixture.AssertArrow("Model", ListSortDirection.Ascending);
            fixture.Grid.ClickHeader(fixture.Columns["Model"]);
            Sequence(["second", "first"], fixture.Ids); fixture.AssertArrow("Model", ListSortDirection.Descending);
            var missing = refreshed with { Record = refreshed.Record with { Model = null } };
            fixture.Controller.SetRows([first, missing]);
            Check(ReferenceEquals(missing, fixture.Grid.SelectedItem)); Equal("未取得", missing.Model);
            fixture.AssertArrow("Model", ListSortDirection.Descending);
        });
        Test("pinned chats precede newer unpinned chats while both groups keep updated descending", () =>
        {
            var fixture = new GridFixture();
            fixture.Controller.SetRows([
                Row("unpinned-new", "A", minute: 100),
                Row("pinned-old", "B", minute: -100) with { IsPinned = true },
                Row("unpinned-old", "C", minute: -50),
                Row("pinned-new", "D", minute: -10) with { IsPinned = true }
            ]);
            Sequence(["pinned-new", "pinned-old", "unpinned-new", "unpinned-old"], fixture.Ids);
            fixture.AssertArrow(ChatGridController.UpdatedMember, ListSortDirection.Descending);
        });
        Test("pinned groups remain first under ascending and descending title header sorts", () =>
        {
            var fixture = new GridFixture();
            fixture.Controller.SetRows([
                Row("unpinned-a", "Alpha"), Row("pinned-z", "Zulu") with { IsPinned = true },
                Row("unpinned-y", "Yankee"), Row("pinned-b", "Bravo") with { IsPinned = true }
            ]);
            fixture.Grid.ClickHeader(fixture.Title);
            Sequence(["pinned-b", "pinned-z", "unpinned-a", "unpinned-y"], fixture.Ids);
            fixture.AssertArrow("Title", ListSortDirection.Ascending);
            fixture.Grid.ClickHeader(fixture.Title);
            Sequence(["pinned-z", "pinned-b", "unpinned-y", "unpinned-a"], fixture.Ids);
            fixture.AssertArrow("Title", ListSortDirection.Descending);
        });
        Test("pin and unpin replacements retain selected technical ID and selected sort", () =>
        {
            var fixture = new GridFixture(); var selected = Row("selected", "Zulu"); var other = Row("other", "Alpha");
            fixture.Controller.SetRows([selected, other]); fixture.Grid.ClickHeader(fixture.Title); fixture.Grid.SelectedItem = selected;
            var pinned = selected with { IsPinned = true };
            fixture.Controller.SetRows([pinned, other]);
            Sequence(["selected", "other"], fixture.Ids); Check(ReferenceEquals(pinned, fixture.Grid.SelectedItem));
            var unpinned = pinned with { IsPinned = false };
            fixture.Controller.SetRows([unpinned, other]);
            Sequence(["other", "selected"], fixture.Ids); Check(ReferenceEquals(unpinned, fixture.Grid.SelectedItem));
            fixture.AssertArrow("Title", ListSortDirection.Ascending);
        });
        Test("pinned groups survive an additional page and refreshed row objects", () =>
        {
            var fixture = new GridFixture(); var pinned = Row("pinned", "Pinned", project: "Beta", minute: -100) with { IsPinned = true };
            fixture.Controller.SetRows([pinned, Row("existing", "Existing", project: "Zulu")]);
            fixture.Grid.ClickHeader(fixture.Project); fixture.Grid.SelectedItem = pinned;
            fixture.Controller.SetRows([
                pinned, Row("existing", "Existing", project: "Zulu"),
                Row("new-page", "New", project: "Alpha", minute: 500)
            ]);
            Sequence(["pinned", "new-page", "existing"], fixture.Ids);
            var refreshed = pinned with { Record = pinned.Record with { Title = "Renamed title", UpdatedAt = Now.AddDays(-2) } };
            fixture.Controller.SetRows([
                refreshed, Row("existing", "Updated", project: "Zulu", minute: 1),
                Row("new-page", "New", project: "Alpha", minute: 500),
                Row("pinned-additional", "Additional", project: "Alpha", minute: -1000) with { IsPinned = true }
            ]);
            Sequence(["pinned-additional", "pinned", "new-page", "existing"], fixture.Ids);
            Check(ReferenceEquals(refreshed, fixture.Grid.SelectedItem)); fixture.AssertArrow("ProjectReference", ListSortDirection.Ascending);
        });
        Test("pinned IDs round-trip in isolated settings without losing other preferences", () =>
        {
            using var fixture = new SettingsFixture();
            const string first = "00000000-0000-4000-8000-000000000001";
            const string second = "00000000-0000-4000-8000-000000000002";
            var settings = new AppSettings
            {
                HistoryDirectory = @"C:\synthetic-history", AutoRefresh = false, GlobalShortcut = true,
                Width = 1234, Height = 678,
                ColumnWidthsById = new Dictionary<string, double> { ["Title"] = 321, ["ProjectReference"] = 234 },
                PinnedThreadIds = new HashSet<string>(StringComparer.Ordinal) { first, second }
            };
            Check(settings.Save(fixture.Path), "isolated settings save failed");
            using (var json = JsonDocument.Parse(File.ReadAllText(fixture.Path)))
            {
                var pins = json.RootElement.GetProperty("PinnedThreadIds");
                Equal(JsonValueKind.Array, pins.ValueKind); Equal(2, pins.GetArrayLength());
                Check(pins.EnumerateArray().All(value => value.ValueKind == JsonValueKind.String));
                Check(pins.EnumerateArray().Select(value => value.GetString()).ToHashSet().SetEquals([first, second]));
            }
            var loaded = AppSettings.Load(fixture.Path);
            Check(loaded.PinnedThreadIds.SetEquals([first, second]));
            Equal(settings.HistoryDirectory, loaded.HistoryDirectory); Equal(false, loaded.AutoRefresh); Equal(true, loaded.GlobalShortcut);
            Equal(1234d, loaded.Width); Equal(678d, loaded.Height);
            Equal(321d, loaded.ColumnWidthsById!["Title"]); Equal(234d, loaded.ColumnWidthsById["ProjectReference"]);
            loaded.PinnedThreadIds.Remove(first); Check(loaded.Save(fixture.Path));
            Check(AppSettings.Load(fixture.Path).PinnedThreadIds.SetEquals([second]));
        });
        Test("legacy settings without pinned IDs and explicit null pins load as empty sets", () =>
        {
            using var fixture = new SettingsFixture();
            foreach (var json in new[]
            {
                """{"AutoRefresh":false,"GlobalShortcut":true,"Width":1200,"Height":700}""",
                """{"AutoRefresh":false,"GlobalShortcut":true,"Width":1200,"Height":700,"PinnedThreadIds":null}"""
            })
            {
                File.WriteAllText(fixture.Path, json);
                var loaded = AppSettings.Load(fixture.Path);
                Check(loaded.PinnedThreadIds is not null); Equal(0, loaded.PinnedThreadIds!.Count);
                Equal(false, loaded.AutoRefresh); Equal(true, loaded.GlobalShortcut); Equal(1200d, loaded.Width); Equal(700d, loaded.Height);
            }
        });
        Test("status column is shown only on request and hidden sort falls back to updated descending", () =>
        {
            var fixture = new GridFixture();
            fixture.Controller.SetRows([Row("old", "A", minute: -20, state: RuntimeState.Active), Row("new", "B", minute: 1, state: RuntimeState.Idle)]);
            Equal(Visibility.Collapsed, fixture.Status.Visibility);
            fixture.Controller.SetRuntimeAvailability(true); Equal(Visibility.Visible, fixture.Status.Visibility);
            fixture.Grid.ClickHeader(fixture.Status); fixture.AssertArrow("Status", ListSortDirection.Ascending);
            fixture.Controller.SetRuntimeAvailability(false);
            Equal(Visibility.Collapsed, fixture.Status.Visibility); Sequence(["new", "old"], fixture.Ids);
            fixture.AssertArrow(ChatGridController.UpdatedMember, ListSortDirection.Descending);
            fixture.Controller.SetRuntimeAvailability(true); fixture.AssertArrow(ChatGridController.UpdatedMember, ListSortDirection.Descending);
        });
        Test("hiding runtime retains a manually selected project or title sort", () =>
        {
            foreach (var member in new[] { "Title", "ProjectReference" })
            {
                var fixture = new GridFixture();
                fixture.Controller.SetRows([Row("z", "Zulu", project: "Zulu"), Row("a", "Alpha", project: "Alpha")]);
                fixture.Controller.SetRuntimeAvailability(true); fixture.Grid.ClickHeader(fixture.Columns[member]);
                fixture.Controller.SetRuntimeAvailability(false);
                Sequence(["a", "z"], fixture.Ids); fixture.AssertArrow(member, ListSortDirection.Ascending);
                fixture.Controller.SetRuntimeAvailability(true); fixture.AssertArrow(member, ListSortDirection.Ascending);
            }
        });
        Test("hidden or unknown sort members cannot replace a valid chosen sort", () =>
        {
            var fixture = new GridFixture(); fixture.Controller.SetRows([Row("a", "Alpha"), Row("z", "Zulu")]);
            fixture.Grid.ClickHeader(fixture.Title);
            fixture.Controller.SortBy("Status", ListSortDirection.Descending);
            fixture.Controller.SortBy("RemovedPreview", ListSortDirection.Ascending);
            Sequence(["a", "z"], fixture.Ids); fixture.AssertArrow("Title", ListSortDirection.Ascending);
        });
        Test("removing the selected ID clears selection without changing the chosen sort", () =>
        {
            var fixture = new GridFixture(); var selected = Row("gone", "Gone");
            fixture.Controller.SetRows([selected, Row("keep", "Keep")]); fixture.Grid.SelectedItem = selected;
            fixture.Grid.ClickHeader(fixture.Title); fixture.Controller.SetRows([Row("keep", "Keep", minute: 1)]);
            Check(fixture.Grid.SelectedItem is null); fixture.AssertArrow("Title", ListSortDirection.Ascending);
        });
        Test("expired disconnected future and unknown-only live snapshots hide runtime column", () =>
        {
            var active = Row("active", "A", state: RuntimeState.Active).Record;
            var unknown = active with { State = RuntimeState.Unknown };
            foreach (var live in new[]
            {
                Snapshot(ConnectionState.Live, [active], Now - MaxAge - TimeSpan.FromTicks(1)),
                Snapshot(ConnectionState.Unavailable, [active]), Snapshot(ConnectionState.TimedOut, [active]),
                Snapshot(ConnectionState.Incompatible, [active]), Snapshot(ConnectionState.HistoryOnly, [active]),
                Snapshot(ConnectionState.Live, [active], Now.AddSeconds(6)),
                Snapshot(ConnectionState.Live, [unknown]), Snapshot(ConnectionState.Live, []),
                Snapshot(ConnectionState.Live, [active with { Id = " " }])
            })
            {
                var fixture = new GridFixture(); fixture.Controller.SetRuntimeAvailability(true);
                Check(!ChatMerge.HasFreshRuntime(live, Now, MaxAge));
                fixture.Controller.SetRuntimeAvailability(ChatMerge.HasFreshRuntime(live, Now, MaxAge));
                Equal(Visibility.Collapsed, fixture.Status.Visibility);
            }
        });
        Test("fresh explicit states including idle allow runtime column without claiming business completion", () =>
        {
            foreach (var state in Enum.GetValues<RuntimeState>().Where(s => s != RuntimeState.Unknown))
            {
                var live = Snapshot(ConnectionState.Live, [Row("known", "K", state: state).Record], Now - MaxAge);
                Check(ChatMerge.IsFresh(live, Now, MaxAge)); Check(ChatMerge.HasFreshRuntime(live, Now, MaxAge));
                var fixture = new GridFixture(); fixture.Controller.SetRuntimeAvailability(ChatMerge.HasFreshRuntime(live, Now, MaxAge));
                Equal(Visibility.Visible, fixture.Status.Visibility); Check(!RuntimeStates.Label(state).Contains("完了", StringComparison.Ordinal));
            }
        });
        Test("legacy six-width migration maps retained identities and never assigns removed widths to project", () =>
        {
            var fixture = new GridFixture();
            fixture.Controller.RestoreColumnWidths(null, [111, 222, 333, 999, 444, 888]);
            Equal(111d, fixture.Status.Width.Value); Equal(222d, fixture.Title.Width.Value);
            Equal(444d, fixture.Updated.Width.Value);
            Equal(190d, fixture.Project.Width.Value);
            Equal(180d, fixture.Columns["Model"].Width.Value);
            Equal(100d, fixture.Columns["ReasoningEffort"].Width.Value);
        });
        Test("column width dictionary ignores removed folder and follows identity across column order changes", () =>
        {
            var first = new GridFixture();
            first.Controller.RestoreColumnWidths(new Dictionary<string, double>
            {
                ["Title"] = 321, ["ProjectReference"] = 234, ["Location"] = 345,
                [ChatGridController.UpdatedMember] = 167, ["Status"] = 156, ["ReasoningEffort"] = 123
            }, null);
            Equal(180d, first.Columns["Model"].Width.Value);
            first.Columns["Model"].Width = new DataGridLength(218);
            first.Controller.SetRuntimeAvailability(true); first.Layout();
            var captured = first.Controller.CaptureColumnWidths();
            Equal(6, captured.Count); Equal(234d, captured["ProjectReference"]); Equal(123d, captured["ReasoningEffort"]);
            Equal(218d, captured["Model"]);
            Check(!captured.ContainsKey("Location"));
            var second = new GridFixture(reverseColumns: true);
            second.Title.DisplayIndex = 1; second.Project.DisplayIndex = 0;
            second.Controller.RestoreColumnWidths(captured, [900, 900, 900, 900, 900, 900]);
            foreach (var (member, width) in captured) Equal(width, second.Columns[member].Width.Value);
        });
        Test("invalid stored widths are skipped while excessive widths are capped", () =>
        {
            var fixture = new GridFixture();
            fixture.Controller.RestoreColumnWidths(new Dictionary<string, double>
            {
                ["Title"] = double.NaN, ["ProjectReference"] = double.PositiveInfinity,
                ["Location"] = -20, [ChatGridController.UpdatedMember] = 59, ["Status"] = 5000, ["removed-column"] = 600
            }, null);
            Equal(260d, fixture.Title.Width.Value); Equal(190d, fixture.Project.Width.Value);
            Equal(145d, fixture.Updated.Width.Value);
            Equal(1500d, fixture.Status.Width.Value);
            fixture.Controller.RestoreColumnWidths(null, [901, 902, 903, 904, 905]);
            Equal(260d, fixture.Title.Width.Value); Equal(190d, fixture.Project.Width.Value);
        });
        Test("project reference is labeled separately and folder remains the recorded working directory", () =>
        {
            var row = Row("reference", "Original exact title", project: "参考プロジェクト") with
            { Record = Row("reference", "Original exact title", project: "参考プロジェクト").Record with { Project = "different-live-project" } };
            Equal("参考プロジェクト", row.ProjectReference); Equal(@"C:\fixture\work", row.Location);
            Check(row.ProjectReferenceTooltip.Contains("現在の所属を保証しません", StringComparison.Ordinal));
            var missing = Row("missing", "No match"); Equal("未取得", missing.ProjectReference);
            Check(missing.ProjectReferenceTooltip.Contains("未一致", StringComparison.Ordinal));
            Equal("Original exact title", row.ToString());
        });
        Test("test harness never creates an Application or visible top-level window", () =>
        {
            Check(Application.Current is null, "tests must not instantiate the real app");
            Equal(ApartmentState.STA, Thread.CurrentThread.GetApartmentState());
        });
    }

    private static ChatRow Row(string id, string title, string? project = null, int minute = 0, RuntimeState state = RuntimeState.Unknown)
        => new(new ChatRecord(id, title, @"C:\fixture\work", "synthetic preview", Now.AddMinutes(minute), false, false,
            State: state, ProjectReferenceName: project), false);
    private static LiveSnapshot Snapshot(ConnectionState connection, ChatRecord[] rows, DateTimeOffset? at = null)
        => new(connection, rows, "synthetic fixture", at ?? Now);
    private static ComboBox HistoryFilterCombo() => new()
    {
        ItemsSource = HistoryFilters.Choices,
        DisplayMemberPath = nameof(HistoryFilterChoice.Label),
        SelectedValuePath = nameof(HistoryFilterChoice.Value),
        SelectedIndex = 0
    };
    private static void Test(string name, Action action) => Tests.Add((name, action));
    private static void Check(bool value, string message = "Assertion failed") { if (!value) throw new InvalidOperationException(message); }
    private static void Equal<T>(T expected, T actual)
    { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new InvalidOperationException($"Expected {expected}; received {actual}"); }
    private static void Sequence(string[] expected, string[] actual)
    { Check(expected.SequenceEqual(actual), $"Expected [{string.Join(",", expected)}]; received [{string.Join(",", actual)}]"); }

    private sealed class SortingDataGrid : DataGrid
    {
        public bool ClickHeader(DataGridColumn column)
        {
            var args = new DataGridSortingEventArgs(column);
            OnSorting(args);
            return args.Handled;
        }
    }

    private sealed class SettingsFixture : IDisposable
    {
        private readonly string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SaruCodex.App.Tests-" + Guid.NewGuid().ToString("N"));
        public string Path => System.IO.Path.Combine(root, "settings.json");
        public SettingsFixture() => Directory.CreateDirectory(root);
        public void Dispose()
        {
            string fullPath = System.IO.Path.GetFullPath(root);
            if (!fullPath.StartsWith(System.IO.Path.GetFullPath(System.IO.Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)
                || !System.IO.Path.GetFileName(fullPath).StartsWith("SaruCodex.App.Tests-", StringComparison.Ordinal))
                throw new InvalidOperationException("Unsafe fixture cleanup path");
            Directory.Delete(fullPath, recursive: true);
        }
    }

    private sealed class GridFixture
    {
        public SortingDataGrid Grid { get; } = new()
        {
            AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false,
            CanUserSortColumns = true, SelectionMode = DataGridSelectionMode.Single
        };
        public Dictionary<string, DataGridTextColumn> Columns { get; } = new(StringComparer.Ordinal);
        public ChatGridController Controller { get; }
        public DataGridTextColumn Title => Columns["Title"];
        public DataGridTextColumn Project => Columns["ProjectReference"];
        public DataGridTextColumn Status => Columns["Status"];
        public DataGridTextColumn Updated => Columns[ChatGridController.UpdatedMember];
        public string[] Ids => Grid.Items.Cast<ChatRow>().Select(row => row.Record.Id).ToArray();

        public GridFixture(bool reverseColumns = false)
        {
            foreach (var (member, width) in new[] { ("Title", 260d), ("ProjectReference", 190d), ("Model", 180d), ("ReasoningEffort", 100d), (ChatGridController.UpdatedMember, 145d), ("Status", 155d) })
                Columns.Add(member, new DataGridTextColumn { Header = member, Binding = new Binding(member), SortMemberPath = member, Width = width });
            foreach (var column in reverseColumns ? Columns.Values.Reverse() : Columns.Values) Grid.Columns.Add(column);
            Status.Visibility = Visibility.Collapsed;
            Controller = new ChatGridController(Grid, Status);
        }
        public void Layout()
        {
            Grid.Measure(new Size(1800, 600)); Grid.Arrange(new Rect(0, 0, 1800, 600)); Grid.UpdateLayout();
        }
        public void AssertArrow(string member, ListSortDirection direction)
        {
            Equal((ListSortDirection?)direction, Columns[member].SortDirection);
            Equal(1, Grid.Columns.Count(column => column.SortDirection is not null));
        }
        public void AssertCurrentTitleRow(string id)
        {
            Equal(id, ((ChatRow)Grid.SelectedItem).Record.Id);
            Check(ReferenceEquals(Grid.SelectedItem, Grid.CurrentCell.Item));
            Check(ReferenceEquals(Title, Grid.CurrentCell.Column));
        }
    }
}
