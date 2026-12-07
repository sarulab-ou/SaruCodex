using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SaruCodex.Core;
using SaruCodex.Core.History;

namespace SaruCodex.Tests;

internal static class RolloutMessageTests
{
    private const string Id = "00000000-0000-0000-0000-000000000001";
    private static readonly DateTimeOffset Stamp = DateTimeOffset.Parse("2026-12-07T03:00:00Z");
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static void Register(Action<string, Func<Task>> add)
    {
        add("rollout preview selects the latest saved commentary rather than the latest final answer", async () =>
        {
            using var fixture = new Fixture();
            fixture.Write(Message("assistant", "earlier final"), Message("assistant", "latest commentary", phase: "commentary", timestamp: Stamp.AddSeconds(1)));
            var preview = await fixture.Read();
            Program.Equal(MessagePreviewState.Available, preview.State); Program.Equal("latest commentary", preview.Text);
            Program.Equal("assistant", preview.Role); Program.Equal("commentary", preview.Phase); Program.Equal(Stamp.AddSeconds(1), preview.Timestamp);
        });
        add("rollout preview selects a newer user message instead of falling back to the assistant", async () =>
        {
            using var fixture = new Fixture();
            fixture.Write(Message("assistant", "previous assistant"), Message("user", "new user request", phase: null, timestamp: Stamp.AddSeconds(2)));
            var preview = await fixture.Read();
            Program.Equal(MessagePreviewState.Available, preview.State); Program.Equal("new user request", preview.Text);
            Program.Equal("user", preview.Role); Program.Equal(Stamp.AddSeconds(2), preview.Timestamp);
        });
        add("rollout preview follows saved message order and refreshes after the file is appended", async () =>
        {
            using var fixture = new Fixture();
            fixture.Write(Message("user", "newer clock", phase: null, timestamp: Stamp.AddMinutes(10)), Message("assistant", "later saved", timestamp: Stamp));
            Program.Equal("later saved", (await fixture.Read()).Text);
            File.AppendAllText(fixture.Path, Message("user", "appended user", phase: null) + "\n", Utf8);
            var appended = await fixture.Read(); Program.Equal("appended user", appended.Text); Program.Equal("user", appended.Role);
        });
        add("rollout preview excludes system developer tool reasoning events and tool-directed assistant content", async () =>
        {
            using var fixture = new Fixture();
            fixture.Write(Message("user", "visible message", phase: null), Message("system", "private system", phase: null),
                Message("developer", "private developer", phase: null), Message("tool", "private tool", phase: null),
                Item(new JsonObject { ["type"] = "reasoning", ["summary"] = "private reasoning" }),
                Item(new JsonObject { ["type"] = "function_call", ["arguments"] = "private arguments" }),
                Encode(new JsonObject { ["type"] = "event_msg", ["payload"] = new JsonObject { ["type"] = "token_count", ["info"] = "non-message event" } }),
                Message("assistant", "tool-directed content", recipient: "functions.exec"));
            var preview = await fixture.Read(); Program.Equal(MessagePreviewState.Available, preview.State);
            Program.Equal("visible message", preview.Text); Program.Equal("user", preview.Role);
        });
        add("rollout preview supports legacy user-facing assistant channels and multiple text blocks", async () =>
        {
            using var fixture = new Fixture();
            foreach (string channel in new[] { "commentary", "final" })
            {
                fixture.Write(Message("assistant", "legacy visible", phase: null, channel: channel));
                var legacy = await fixture.Read(); Program.Equal(MessagePreviewState.Available, legacy.State); Program.Equal("legacy visible", legacy.Text);
            }
            fixture.Write(Message("user", null, phase: null, content: new JsonArray(
                new JsonObject { ["type"] = "input_text", ["text"] = "first block" },
                new JsonObject { ["type"] = "input_image", ["image_url"] = "fixture-image" },
                new JsonObject { ["type"] = "input_text", ["text"] = "second block" })));
            var combined = await fixture.Read(); Program.Equal(MessagePreviewState.Available, combined.State);
            Program.Check(combined.Text.Contains("first block", StringComparison.Ordinal) && combined.Text.Contains("second block", StringComparison.Ordinal));
            Program.Check(!combined.Text.Contains("fixture-image", StringComparison.Ordinal));
        });
        add("rollout latest attachment-only or empty message never shows a previous message body", async () =>
        {
            using var fixture = new Fixture();
            foreach (JsonArray content in new[] {
                new JsonArray(new JsonObject { ["type"] = "input_image", ["image_url"] = "fixture-image" }),
                new JsonArray(new JsonObject { ["type"] = "input_file", ["file_id"] = "fixture-file" }),
                new JsonArray(new JsonObject { ["type"] = "input_audio", ["data"] = "fixture-audio" }),
                new JsonArray(), new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = "" })
            })
            {
                fixture.Write(Message("assistant", "obsolete body"), Message("user", null, phase: null, content: content));
                var preview = await fixture.Read(); Program.Equal(MessagePreviewState.Available, preview.State); Program.Equal("user", preview.Role);
                Program.Check(preview.Text.Length > 0 && !preview.Text.Contains("obsolete", StringComparison.Ordinal));
            }
        });
        add("rollout partial or malformed newest JSON cannot silently expose an older message as latest", async () =>
        {
            using var fixture = new Fixture();
            foreach (string suffix in new[] { "{\"type\":\"response_item\",\"payload\":", "{broken JSON}\n" })
            {
                fixture.WriteRaw(Header() + "\n" + Message("assistant", "older saved body") + "\n" + suffix);
                var preview = await fixture.Read(); Program.Equal(MessagePreviewState.Unavailable, preview.State); Program.Equal("", preview.Text);
            }
        });
        add("rollout accepts a complete newest JSON object without an EOF newline", async () =>
        {
            using var fixture = new Fixture(); fixture.WriteRaw(Header() + "\n" + Message("user", "complete EOF", phase: null));
            var preview = await fixture.Read(); Program.Equal(MessagePreviewState.Available, preview.State); Program.Equal("complete EOF", preview.Text);
        });
        add("rollout distinguishes no saved user-facing messages from a missing or locked file", async () =>
        {
            using var fixture = new Fixture(); fixture.Write(Item(new JsonObject { ["type"] = "reasoning", ["summary"] = "excluded" }));
            Program.Equal(MessagePreviewState.NoMessage, (await fixture.Read()).State);
            File.Delete(fixture.Path); Program.Equal(MessagePreviewState.Unavailable, (await fixture.Read()).State);
            fixture.Write(Message("assistant", "locked fixture"));
            using var locked = new FileStream(fixture.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Program.Equal(MessagePreviewState.Unavailable, (await fixture.Read().WaitAsync(TimeSpan.FromSeconds(3))).State);
        });
        add("rollout rejects mismatched absent malformed or oversized session identity metadata", async () =>
        {
            using var fixture = new Fixture();
            foreach (string header in new[] { Header("00000000-0000-0000-0000-000000000002"), "{}", "{broken}",
                Encode(new JsonObject { ["type"] = "session_meta", ["payload"] = new JsonObject { ["id"] = Id, ["padding"] = new string('x', 65536) } }) })
            {
                fixture.WriteRaw(header + "\n" + Message("assistant", "must remain hidden") + "\n");
                var preview = await fixture.Read(); Program.Equal(MessagePreviewState.Unavailable, preview.State); Program.Equal("", preview.Text);
            }
        });
        add("rollout rejects paths outside session storage and never uses Codex messages for ChatGPT rows", async () =>
        {
            using var fixture = new Fixture(); fixture.Write(Message("assistant", "private fixture body"));
            string outside = System.IO.Path.Combine(fixture.Root, "outside.jsonl"); File.Copy(fixture.Path, outside);
            string sibling = System.IO.Path.Combine(fixture.Home, "sessions-other", "fixture.jsonl"); Directory.CreateDirectory(System.IO.Path.GetDirectoryName(sibling)!); File.Copy(fixture.Path, sibling);
            foreach (string path in new[] { outside, sibling, System.IO.Path.Combine(fixture.Home, "sessions", "..", "sessions-other", "fixture.jsonl") })
            {
                var preview = await fixture.Provider.ReadAsync(fixture.Chat with { RolloutPath = path }, CancellationToken.None);
                Program.Equal(MessagePreviewState.Unsupported, preview.State); Program.Equal("", preview.Text);
            }
            var web = await fixture.Provider.ReadAsync(fixture.Chat with { Source = ChatSource.ChatGpt, AccountScope = "fixture-account" }, CancellationToken.None);
            Program.Equal(MessagePreviewState.Unsupported, web.State); Program.Equal("", web.Text);
        });
        add("rollout changed message schema is explicit and cannot fall back to old body text", async () =>
        {
            using var fixture = new Fixture(); fixture.Write(Message("assistant", "old body"), Item(new JsonObject
            {
                ["type"] = "message", ["role"] = "user", ["content"] = "unrecognized serialized body"
            }));
            var preview = await fixture.Read(); Program.Equal(MessagePreviewState.Unsupported, preview.State); Program.Equal("", preview.Text);
        });
        add("rollout saved assistant messages do not require a completion status", async () =>
        {
            using var fixture = new Fixture();
            foreach (string? status in new string?[] { null, "completed", "in_progress" })
            {
                var message = JsonNode.Parse(Message("assistant", "saved commentary", phase: "commentary"))!.AsObject();
                if (status is null) message["payload"]!.AsObject().Remove("status"); else message["payload"]!["status"] = status;
                fixture.Write(Encode(message)); var preview = await fixture.Read();
                Program.Equal(MessagePreviewState.Available, preview.State); Program.Equal("saved commentary", preview.Text);
                Program.Equal("commentary", preview.Phase);
            }
        });
        add("rollout provenance retains human text while excluding tagged injected context parts", async () =>
        {
            using var fixture = new Fixture();
            var message = JsonNode.Parse(Message("user", null, phase: null, content: new JsonArray(
                new JsonObject { ["type"] = "input_text", ["text"] = "internal system fixture" },
                new JsonObject { ["type"] = "input_text", ["text"] = "actual user fixture" },
                new JsonObject { ["type"] = "input_text", ["text"] = "internal tool fixture" })))!.AsObject();
            message["payload"]!["internal_chat_message_metadata_passthrough"] = Metadata("system", "user", "tool");
            fixture.Write(Encode(message)); var preview = await fixture.Read();
            Program.Equal(MessagePreviewState.Available, preview.State); Program.Equal("actual user fixture", preview.Text); Program.Equal("user", preview.Role);
            foreach (string provenance in new[] { "system", "developer", "tool", "internal", "context", "agent" })
            {
                var internalMessage = JsonNode.Parse(Message("user", "injected context fixture", phase: null))!.AsObject();
                internalMessage["payload"]!["internal_chat_message_metadata_passthrough"] = Metadata(provenance);
                fixture.Write(Message("assistant", "latest actual utterance"), Encode(internalMessage));
                Program.Equal("latest actual utterance", (await fixture.Read()).Text);
            }
        });
        add("rollout unknown provenance or mismatched metadata blocks fallback to older text", async () =>
        {
            using var fixture = new Fixture();
            foreach (var metadata in new[] { Metadata("future-origin"), Metadata("user", "system"), new JsonObject { ["content_item_metadata"] = "unexpected" } })
            {
                var message = JsonNode.Parse(Message("user", "unclassified content", phase: null))!.AsObject();
                message["payload"]!["internal_chat_message_metadata_passthrough"] = metadata;
                fixture.Write(Message("assistant", "obsolete content"), Encode(message));
                var preview = await fixture.Read(); Program.Equal(MessagePreviewState.Unsupported, preview.State); Program.Equal("", preview.Text);
            }
        });
        add("rollout unsupported message channels content and alternate envelopes never masquerade as latest known text", async () =>
        {
            using var fixture = new Fixture();
            foreach (string message in new[] { Message("assistant", "unclassified phase", phase: "future-phase"),
                Message("assistant", "unclassified channel", channel: "future-channel"), Message("assistant", "unclassified legacy", phase: null),
                Message("user", null, phase: null, content: new JsonArray(new JsonObject { ["type"] = "future-content", ["text"] = "unclassified" })),
                Encode(new JsonObject { ["type"] = "event_msg", ["payload"] = new JsonObject { ["type"] = "agent_message", ["message"] = "alternate format" } }) })
            {
                fixture.Write(Message("assistant", "obsolete content"), message);
                var preview = await fixture.Read(); Program.Equal(MessagePreviewState.Unsupported, preview.State); Program.Equal("", preview.Text);
            }
        });
        add("rollout bounded tail finds a recent message after oversized UTF8 content", async () =>
        {
            using var fixture = new Fixture();
            fixture.Write(Message("assistant", "old body"), Padding(new string('界', 800000)), Message("user", "recent bounded result", phase: null));
            var preview = await fixture.Read().WaitAsync(TimeSpan.FromSeconds(5));
            Program.Equal(MessagePreviewState.Available, preview.State); Program.Equal("recent bounded result", preview.Text);
        });
        add("rollout bounded tail never reports no messages when earlier content was not scanned", async () =>
        {
            using var fixture = new Fixture(); fixture.Write(Message("assistant", "outside the tail"), Padding(new string('x', 2 * 1024 * 1024 + 1024)));
            var preview = await fixture.Read().WaitAsync(TimeSpan.FromSeconds(5));
            Program.Equal(MessagePreviewState.Unavailable, preview.State); Program.Equal("", preview.Text);
        });
        add("rollout preview limits long message text without splitting a surrogate pair", async () =>
        {
            using var fixture = new Fixture(); fixture.Write(Message("assistant", new string('a', 999) + "🐒rest of fixture"));
            var preview = await fixture.Read(); Program.Equal(MessagePreviewState.Available, preview.State);
            Program.Check(preview.Text.Length <= 1000 && preview.Text.Length >= 999);
            Program.Check(!char.IsHighSurrogate(preview.Text[^1]));
        });
        add("rollout cancellation propagates without altering any saved data", async () =>
        {
            using var fixture = new Fixture(); fixture.Write(Message("user", "cancelled read", phase: null));
            byte[] before = File.ReadAllBytes(fixture.Path); using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            await Program.Throws<OperationCanceledException>(() => fixture.Provider.ReadAsync(fixture.Chat, cancelled.Token));
            Program.Check(before.SequenceEqual(File.ReadAllBytes(fixture.Path)));
        });
        add("rollout reads a readonly file without modifying bytes timestamps or creating side files", async () =>
        {
            using var fixture = new Fixture(); fixture.Write(Message("assistant", "readonly fixture"));
            byte[] hash = SHA256.HashData(File.ReadAllBytes(fixture.Path)); DateTime written = File.GetLastWriteTimeUtc(fixture.Path);
            var files = Directory.GetFiles(fixture.Home, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();
            File.SetAttributes(fixture.Path, File.GetAttributes(fixture.Path) | FileAttributes.ReadOnly);
            var preview = await fixture.Read(); Program.Equal(MessagePreviewState.Available, preview.State);
            Program.Check(hash.SequenceEqual(SHA256.HashData(File.ReadAllBytes(fixture.Path)))); Program.Equal(written, File.GetLastWriteTimeUtc(fixture.Path));
            Program.Check(files.SequenceEqual(Directory.GetFiles(fixture.Home, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)));
            Program.Check((File.GetAttributes(fixture.Path) & FileAttributes.ReadOnly) != 0);
        });
    }

    private static string Header(string id = Id) => Encode(new JsonObject
        { ["type"] = "session_meta", ["timestamp"] = Stamp.ToString("O"), ["payload"] = new JsonObject { ["id"] = id } });
    private static string Message(string role, string? text, string? phase = "final_answer", string? channel = null,
        string? recipient = null, DateTimeOffset? timestamp = null, JsonArray? content = null)
    {
        var payload = new JsonObject { ["type"] = "message", ["role"] = role, ["status"] = "completed",
            ["content"] = content ?? new JsonArray(new JsonObject { ["type"] = role == "user" ? "input_text" : "output_text", ["text"] = text }) };
        if (phase is not null) payload["phase"] = phase;
        if (channel is not null) payload["channel"] = channel;
        if (recipient is not null) payload["recipient"] = recipient;
        return Item(payload, timestamp);
    }
    private static string Item(JsonObject payload, DateTimeOffset? timestamp = null) => Encode(new JsonObject
        { ["type"] = "response_item", ["timestamp"] = (timestamp ?? Stamp).ToString("O"), ["payload"] = payload });
    private static string Padding(string value) => Encode(new JsonObject
        { ["type"] = "event_msg", ["payload"] = new JsonObject { ["type"] = "token_count", ["fixture"] = value } });
    private static JsonObject Metadata(params string[] types) => new()
    {
        ["content_item_metadata"] = new JsonArray(types.Select(type => (JsonNode)new JsonObject { ["provenance"] = new JsonObject { ["type"] = type } }).ToArray())
    };
    private static string Encode(JsonObject value) => value.ToJsonString(JsonOptions);

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SaruCodex.RolloutTests-" + Guid.NewGuid().ToString("N"));
        public string Home => System.IO.Path.Combine(Root, "codex-home");
        public string Path => System.IO.Path.Combine(Home, "sessions", "2026", "12", "07", "rollout-fixture.jsonl");
        public RolloutMessageProvider Provider { get; }
        public ChatRecord Chat => new(Id, "fixture title", "", "", Stamp, false, false, RolloutPath: Path);
        public Fixture() { Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!); Provider = new(Home); }
        public void Write(params string[] lines) => WriteRaw(Header() + "\n" + string.Join("\n", lines) + "\n");
        public void WriteRaw(string content) => File.WriteAllText(Path, content, Utf8);
        public Task<MessagePreview> Read() => Provider.ReadAsync(Chat, CancellationToken.None);
        public void Dispose()
        {
            string root = System.IO.Path.GetFullPath(Root);
            if (!root.StartsWith(System.IO.Path.GetFullPath(System.IO.Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)
                || !System.IO.Path.GetFileName(root).StartsWith("SaruCodex.RolloutTests-", StringComparison.Ordinal)) throw new InvalidOperationException("Unsafe cleanup path");
            foreach (string file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
                if ((File.GetAttributes(file) & FileAttributes.ReadOnly) != 0) File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            Directory.Delete(root, recursive: true);
        }
    }
}
