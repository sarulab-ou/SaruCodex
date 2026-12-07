using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SaruCodex.Core.History;

/// <summary>
/// Reads a bounded snapshot of an existing local rollout. Text is display data only;
/// no instructions, tool calls, authentication, or runtime status are executed or inferred.
/// </summary>
public sealed class RolloutMessageProvider(string codexHome) : IMessagePreviewProvider
{
    private const int MaxHeaderBytes = 64 * 1024, MaxTailBytes = 2 * 1024 * 1024, MaxTextLength = 1000;
    private static readonly JsonDocumentOptions JsonOptions = new() { MaxDepth = 64 };
    private static MessagePreview Unavailable() => new(MessagePreviewState.Unavailable);
    private static MessagePreview Unsupported(string? role = null, string? phase = null)
        => new(MessagePreviewState.Unsupported, Role: role, Phase: phase);

    public Task<MessagePreview> ReadAsync(ChatRecord chat, CancellationToken cancellationToken)
        => Task.Run(() => Read(chat, cancellationToken), cancellationToken);

    private MessagePreview Read(ChatRecord chat, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (chat.Source != ChatSource.Codex) return Unsupported();
        if (string.IsNullOrWhiteSpace(chat.RolloutPath) || string.IsNullOrWhiteSpace(chat.Id)) return Unavailable();
        try
        {
            string? home = LocalPath(codexHome), path = LocalPath(chat.RolloutPath);
            if (home is null || path is null || !path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) return Unsupported();
            bool contained = new[] { "sessions", "archived_sessions" }.Any(name =>
                path.StartsWith(Path.Combine(home, name) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            if (!contained || !NoReparsePoints(path)) return Unsupported();
            if (new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network) return Unsupported();
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = input.Length;
            if (length == 0 || !MatchesSession(input, chat.Id, token)) return Unavailable();
            long start = Math.Max(0, length - MaxTailBytes);
            input.Position = start;
            byte[] bytes = new byte[(int)(length - start)];
            int offset = 0;
            while (offset < bytes.Length)
            {
                token.ThrowIfCancellationRequested();
                int count = input.Read(bytes, offset, bytes.Length - offset);
                if (count == 0) return Unavailable();
                offset += count;
            }
            if (input.Length != length) return Unavailable();
            int begin = 0;
            if (start != 0)
            {
                // A partial first line can contain UTF-8 fragments and must never be parsed.
                begin = Array.IndexOf(bytes, (byte)'\n') + 1;
                if (begin == 0 || begin == bytes.Length) return Unavailable();
            }
            else if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) begin = 3;
            MessagePreview result = ReadLatest(bytes, begin, start == 0, token);
            token.ThrowIfCancellationRequested();
            // An append/truncate during the read invalidates this snapshot; the next UI refresh retries.
            return input.Length == length ? result : Unavailable();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or JsonException)
        {
            // Never include file paths, JSON fragments, or exception text in diagnostics.
            return Unavailable();
        }
    }

    private static string? LocalPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string path = value.Replace('/', '\\');
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        // Only local absolute drive paths; reject UNC, device/volume namespaces and ADS.
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\'
            || path.AsSpan(2).Contains(':') || path.Any(c => c < ' ' || c is '<' or '>' or '"' or '|' or '*' or '?')) return null;
        if (path[3..].Split('\\').Any(part => part.EndsWith(' ') || (part.EndsWith('.') && part is not ("." or "..")))) return null;
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static bool NoReparsePoints(string path)
    {
        string current = Path.GetPathRoot(path)!;
        foreach (string part in path[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false; }
            catch (FileNotFoundException) { return true; } // The subsequent read reports missing files.
            catch (DirectoryNotFoundException) { return true; }
        }
        return true;
    }

    private static bool MatchesSession(FileStream input, string id, CancellationToken token)
    {
        using var head = new MemoryStream();
        for (int count = 0; count <= MaxHeaderBytes; count++)
        {
            if ((count & 1023) == 0) token.ThrowIfCancellationRequested();
            int value = input.ReadByte();
            if (value == '\n' || value == -1)
            {
                byte[] bytes = head.ToArray();
                int start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
                using var document = JsonDocument.Parse(bytes.AsMemory(start), JsonOptions);
                var root = document.RootElement;
                return root.ValueKind == JsonValueKind.Object && GetString(root, "type") == "session_meta"
                    && root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object
                    && string.Equals(GetString(payload, "id"), id, StringComparison.Ordinal);
            }
            if (count == MaxHeaderBytes) return false;
            head.WriteByte((byte)value);
        }
        return false;
    }

    private static MessagePreview ReadLatest(byte[] bytes, int begin, bool wholeFile, CancellationToken token)
    {
        int end = bytes.Length;
        while (end > begin)
        {
            token.ThrowIfCancellationRequested();
            if (bytes[end - 1] == '\n') { end--; continue; }
            int start = end - 1;
            while (start >= begin && bytes[start] != '\n') start--;
            start++;
            int count = end - start;
            if (count > 0 && bytes[end - 1] == '\r') count--;
            if (count == 0) { end = start; continue; }
            // Parse newest-to-oldest. A malformed/partial newer record blocks fallback to old text.
            using var document = JsonDocument.Parse(bytes.AsMemory(start, count), JsonOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Unsupported();
            string? kind = GetString(root, "type");
            if (kind == "response_item")
            {
                if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) return Unsupported();
                var result = ReadResponse(root, payload, token);
                if (result is not null) return result;
            }
            else if (kind == "event_msg")
            {
                // Older alternate message envelopes are not silently mistaken for a non-message event.
                if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) return Unsupported();
                if (GetString(payload, "type") is "user_message" or "agent_message") return Unsupported();
            }
            else if (kind is not ("session_meta" or "turn_context" or "world_state" or "token_usage_record"
                or "inter_agent_communication_metadata" or "compacted")) return Unsupported();
            end = start;
        }
        return wholeFile ? new(MessagePreviewState.NoMessage) : Unavailable();
    }

    private static MessagePreview? ReadResponse(JsonElement root, JsonElement payload, CancellationToken token)
    {
        string? type = GetString(payload, "type");
        if (type != "message")
            return type is "reasoning" or "function_call" or "function_call_output" or "custom_tool_call" or "custom_tool_call_output"
                or "agent_message" or "web_search_call" or "computer_call" or "computer_call_output" or "code_interpreter_call"
                or "image_generation_call" or "file_search_call" or "mcp_call" or "mcp_list_tools" or "mcp_approval_request"
                or "local_shell_call" or "tool_search_call" or "tool_search_output" ? null : Unsupported();
        string? role = GetString(payload, "role"), phase = GetString(payload, "phase"), channel = GetString(payload, "channel");
        if (role is "system" or "developer" or "tool" or "function") return null;
        if (role is not ("user" or "assistant")) return Unsupported();
        if ((payload.TryGetProperty("phase", out var phaseValue) && phaseValue.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            || (payload.TryGetProperty("channel", out var channelValue) && channelValue.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))) return Unsupported(role);
        if (payload.TryGetProperty("recipient", out var recipient) && recipient.ValueKind != JsonValueKind.Null)
        {
            if (recipient.ValueKind != JsonValueKind.String) return Unsupported(role, phase);
            if (recipient.GetString() != "all") return null;
        }
        if (channel is "analysis" or "commentary_tool" || phase is "analysis" or "reasoning") return null;
        if (channel is not (null or "commentary" or "final")) return Unsupported(role, phase);
        if (role == "assistant" && (phase is not (null or "commentary" or "final_answer")
            || (phase is null && channel is null))) return Unsupported(role, phase);
        if (!payload.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) return Unsupported(role, phase);
        JsonElement metadata = default;
        if (role == "user" && payload.TryGetProperty("internal_chat_message_metadata_passthrough", out var passthrough)
            && (passthrough.ValueKind != JsonValueKind.Object || (passthrough.TryGetProperty("content_item_metadata", out metadata)
                && (metadata.ValueKind != JsonValueKind.Array || metadata.GetArrayLength() != content.GetArrayLength())))) return Unsupported(role, phase);
        var text = new StringBuilder(MaxTextLength);
        bool attachments = false, included = false;
        int index = 0;
        foreach (var part in content.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            if (metadata.ValueKind == JsonValueKind.Array)
            {
                var provenance = ReadProvenance(metadata[index++]);
                if (provenance == Provenance.Unknown) return Unsupported(role, phase);
                if (provenance == Provenance.Internal) continue;
            }
            if (part.ValueKind != JsonValueKind.Object) return Unsupported(role, phase);
            included = true;
            string? partType = GetString(part, "type");
            if (partType == (role == "user" ? "input_text" : "output_text"))
            {
                if (!part.TryGetProperty("text", out var value) || value.ValueKind != JsonValueKind.String) return Unsupported(role, phase);
                string valueText = value.GetString()!;
                if (text.Length != 0 && valueText.Length != 0 && text.Length < MaxTextLength) text.Append('\n');
                int remaining = MaxTextLength - text.Length;
                if (remaining > 0) text.Append(valueText.AsSpan(0, Math.Min(remaining, valueText.Length)));
            }
            else if (partType is "input_image" or "input_file" or "input_audio" or "output_image" or "output_audio") attachments = true;
            else return Unsupported(role, phase);
        }
        if (!included && content.GetArrayLength() > 0) return null; // Explicitly internal context, not a human utterance.
        if (text.Length != 0 && char.IsHighSurrogate(text[^1])) text.Length--;
        string preview = text.ToString();
        if (string.IsNullOrWhiteSpace(preview)) preview = attachments ? "画像・添付ファイルのメッセージ" : "テキストのないメッセージ";
        DateTimeOffset? timestamp = DateTimeOffset.TryParse(GetString(root, "timestamp"), CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var parsed) ? parsed : null;
        return new(MessagePreviewState.Available, preview, timestamp, phase ?? channel, role);
    }

    private enum Provenance { User, Internal, Unknown }
    private static Provenance ReadProvenance(JsonElement metadata)
    {
        if (metadata.ValueKind == JsonValueKind.Null) return Provenance.User; // Older untagged part.
        if (metadata.ValueKind != JsonValueKind.Object) return Provenance.Unknown;
        if (!metadata.TryGetProperty("provenance", out var provenance)) return Provenance.User;
        if (provenance.ValueKind != JsonValueKind.Object) return Provenance.Unknown;
        return GetString(provenance, "type") switch
        {
            "user" => Provenance.User,
            "system" or "developer" or "tool" or "internal" or "context" or "agent" => Provenance.Internal,
            _ => Provenance.Unknown
        };
    }
    private static string? GetString(JsonElement value, string property) => value.TryGetProperty(property, out var result)
        && result.ValueKind == JsonValueKind.String ? result.GetString() : null;
}
