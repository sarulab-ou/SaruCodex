using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using SaruCodex.App;
using SaruCodex.Core;

namespace SaruCodex.App.Tests;

internal static class MessagePreviewTests
{
    public static void Register(Action<string, Action> add)
    {
        add("message previews read only visible Codex rows and reuse completed cache", () => Pump(async () =>
        {
            var requested = new List<string>();
            var provider = new Provider((chat, _) => { requested.Add(chat.Key); return Task.FromResult(Preview(chat.Id)); });
            using var controller = new MessagePreviewController(provider);
            var first = Chat("first"); var hidden = Chat("hidden"); var web = Chat("web") with { Source = ChatSource.ChatGpt, AccountScope = "fixture" };
            var firstCell = controller.GetCell(first, false); var hiddenCell = controller.GetCell(hidden, false); var webCell = controller.GetCell(web, false);
            await controller.LoadVisibleAsync([first.Key, web.Key, first.Key, "unknown:key"]);
            Check(requested.SequenceEqual([first.Key])); Check(firstCell.Text.Contains("first", StringComparison.Ordinal));
            Check(hiddenCell.Text == "未取得"); Check(webCell.Text == "本文未取得");
            await controller.LoadVisibleAsync([first.Key]); Check(requested.Count == 1);
            await controller.LoadVisibleAsync([hidden.Key]); Check(requested.SequenceEqual([first.Key, hidden.Key]));
        }));
        add("message preview invalidation discards late old results and delivers notifications on the UI context", () => Pump(async () =>
        {
            int uiThread = Environment.CurrentManagedThreadId; var notifications = new List<int>(); var old = Pending(); var fresh = Pending(); int calls = 0;
            using var controller = new MessagePreviewController(new Provider((_, _) => ++calls == 1 ? old.Task : fresh.Task));
            var chat = Chat("same"); var cell = controller.GetCell(chat, false);
            cell.PropertyChanged += (_, _) => notifications.Add(Environment.CurrentManagedThreadId);
            var firstRead = controller.LoadVisibleAsync([chat.Key]); controller.Invalidate();
            Check(!cell.Text.Contains("old fixture", StringComparison.Ordinal));
            var secondRead = controller.LoadVisibleAsync([chat.Key]);
            await Task.Run(() => fresh.SetResult(Preview("fresh fixture", "user"))); await secondRead;
            old.SetResult(Preview("old fixture")); await firstRead;
            Check(calls == 2); Check(cell.Text.Contains("fresh fixture", StringComparison.Ordinal)); Check(!cell.Tooltip.Contains("old fixture", StringComparison.Ordinal));
            Check(notifications.Count > 0 && notifications.All(thread => thread == uiThread));
        }));
        add("message preview results are discarded after a row leaves view is pruned or the owner is disposed", () => Pump(async () =>
        {
            foreach (string action in new[] { "hidden", "pruned", "disposed" })
            {
                var pending = Pending(); using var controller = new MessagePreviewController(new Provider((_, _) => pending.Task));
                var chat = Chat("same"); var cell = controller.GetCell(chat, false); var loading = controller.LoadVisibleAsync([chat.Key]);
                if (action == "hidden") await controller.LoadVisibleAsync([]);
                else if (action == "pruned") controller.Prune([]);
                else controller.Dispose();
                pending.SetResult(Preview("late hidden fixture")); await loading;
                Check(!cell.Text.Contains("late hidden fixture", StringComparison.Ordinal)); Check(!cell.Tooltip.Contains("late hidden fixture", StringComparison.Ordinal));
                if (action == "disposed") await controller.LoadVisibleAsync([chat.Key]);
            }
        }));
        add("message preview roles are explicit and failed or stale fetches cannot retain old body text", () => Pump(async () =>
        {
            foreach (string role in new[] { "user", "assistant" })
            {
                bool fail = false; int calls = 0;
                using var controller = new MessagePreviewController(new Provider((_, _) =>
                {
                    calls++;
                    return fail ? Task.FromException<MessagePreview>(new IOException("private failure fixture")) : Task.FromResult(Preview("old body fixture", role));
                }));
                var chat = Chat("same"); var cell = controller.GetCell(chat, false); await controller.LoadVisibleAsync([chat.Key]);
                Check(cell.Text.StartsWith(role == "user" ? "ユーザー:" : "AI:", StringComparison.Ordinal));
                controller.GetCell(chat, true); await controller.LoadVisibleAsync([chat.Key]); Check(calls == 1);
                Check(!cell.Text.Contains("old body fixture", StringComparison.Ordinal)); Check(!cell.Tooltip.Contains("old body fixture", StringComparison.Ordinal));
                controller.GetCell(chat, false); controller.Invalidate(); fail = true; await controller.LoadVisibleAsync([chat.Key]);
                Check(calls == 2); Check(cell.Text == "取得できません");
                Check(!cell.Text.Contains("old body fixture", StringComparison.Ordinal) && !cell.Tooltip.Contains("old body fixture", StringComparison.Ordinal));
                Check(!cell.Tooltip.Contains("private failure fixture", StringComparison.Ordinal));
            }
        }));
        add("message preview metadata changes replace cached rows and reject the former in-flight result", () => Pump(async () =>
        {
            foreach (bool changePath in new[] { false, true })
            {
                var old = Pending(); int calls = 0;
                using var controller = new MessagePreviewController(new Provider((_, _) => ++calls == 1 ? old.Task : Task.FromResult(Preview("updated row fixture"))));
                var chat = Chat("same"); var former = controller.GetCell(chat, false); var loading = controller.LoadVisibleAsync([chat.Key]);
                var changed = changePath ? chat with { RolloutPath = "changed-fixture.jsonl" } : chat with { UpdatedAt = chat.UpdatedAt.AddSeconds(1) };
                var current = controller.GetCell(changed, false); Check(!ReferenceEquals(former, current));
                await controller.LoadVisibleAsync([changed.Key]); old.SetResult(Preview("former row fixture")); await loading;
                Check(calls == 2); Check(current.Text.Contains("updated row fixture", StringComparison.Ordinal));
                Check(!current.Tooltip.Contains("former row fixture", StringComparison.Ordinal));
            }
        }));
    }

    private static ChatRecord Chat(string id) => new(id, "fixture title", "", "", DateTimeOffset.UnixEpoch, false, false, RolloutPath: "fixture.jsonl");
    private static MessagePreview Preview(string text, string role = "assistant") => new(MessagePreviewState.Available, text, DateTimeOffset.UnixEpoch, Role: role);
    private static TaskCompletionSource<MessagePreview> Pending() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static void Check(bool condition) { if (!condition) throw new InvalidOperationException("Message preview assertion failed"); }
    private sealed class Provider(Func<ChatRecord, CancellationToken, Task<MessagePreview>> read) : IMessagePreviewProvider
    {
        public Task<MessagePreview> ReadAsync(ChatRecord chat, CancellationToken cancellationToken) => read(chat, cancellationToken);
    }
    private static void Pump(Func<Task> run)
    {
        var dispatcher = Dispatcher.CurrentDispatcher; var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        try
        {
            Task task = run();
            if (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                var timeout = new DispatcherTimer(DispatcherPriority.Send, dispatcher) { Interval = TimeSpan.FromSeconds(8) };
                timeout.Tick += (_, _) => frame.Continue = false;
                _ = task.ContinueWith(_ => dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => frame.Continue = false)),
                    CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                timeout.Start();
                try { Dispatcher.PushFrame(frame); } finally { timeout.Stop(); }
                if (!task.IsCompleted) throw new InvalidOperationException("Message preview UI-context fixture timed out");
            }
            task.GetAwaiter().GetResult();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }
}
