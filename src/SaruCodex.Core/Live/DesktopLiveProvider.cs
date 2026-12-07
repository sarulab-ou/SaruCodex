using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace SaruCodex.Core.Live;

/// <summary>
/// Probes the existing desktop's tool catalog only. This is deliberately NOT a tools/call client:
/// the inspected desktop contract requires an executor-owned caller, which a standalone app lacks.
/// No CODEX_* execution context, credentials, saved thread IDs, or proxy fallback IDs are used.
/// </summary>
public sealed class DesktopLiveProvider : ILiveProvider
{
    private readonly Func<IReadOnlyList<string>> discover;
    private readonly Func<string, CancellationToken, Task<Stream>> connect;
    private readonly TimeSpan timeout;

    public DesktopLiveProvider() : this(DiscoverPipes, ConnectAsync, TimeSpan.FromSeconds(4)) { }

    public DesktopLiveProvider(Func<IReadOnlyList<string>> discover,
        Func<string, CancellationToken, Task<Stream>> connect, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(discover);
        ArgumentNullException.ThrowIfNull(connect);
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(1))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        this.discover = discover;
        this.connect = connect;
        this.timeout = timeout;
    }

    public async Task<LiveSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            // Re-enumerate on each probe: desktop updates/restarts can replace the pipe name.
            var pipes = discover().Distinct(StringComparer.Ordinal).Take(8).ToArray();
            if (pipes.Length == 0)
                return Result(ConnectionState.Unavailable,
                    "Codexの接続口を検出できません。Codexを開いてから更新してください。保存履歴は別に読み取ります。");

            bool malformed = false;
            foreach (var pipe in pipes)
            {
                try
                {
                    await using var stream = await connect(pipe, deadline.Token);
                    await AppToolsCatalogProtocol.ProbeAsync(stream, deadline.Token);
                    return Result(ConnectionState.HistoryOnly,
                        "Codexへの接続は確認できましたが、このバージョンの内部APIは会話実行元の情報を要求します。独立アプリのライブ取得は未対応です。");
                }
                catch (InvalidDataException) { malformed = true; }
                catch (JsonException) { malformed = true; }
                catch (IOException) { /* A stale pipe may disappear between discovery and connection. */ }
                catch (UnauthorizedAccessException) { /* Try another discovered pipe without elevation. */ }
            }
            return malformed
                ? Result(ConnectionState.Incompatible, "現在のCodexバージョンでは接続応答の形式を確認できません。実行状態は不明です。")
                : Result(ConnectionState.Unavailable, "Codexへ接続できません。Codexの起動と同じWindowsユーザーで実行しているか確認してください。");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Result(ConnectionState.TimedOut, "Codex接続の確認がタイムアウトしました。実行状態は不明です。しばらくしてから更新してください。");
        }
        catch (UnauthorizedAccessException)
        {
            return Result(ConnectionState.Unavailable, "Codex接続口の検出が許可されていません。実行状態は不明です。");
        }
        catch (IOException)
        {
            return Result(ConnectionState.Unavailable, "Codex接続口を読み取れません。実行状態は不明です。");
        }
    }

    private static LiveSnapshot Result(ConnectionState connection, string message) =>
        new(connection, Array.Empty<ChatRecord>(), message, DateTimeOffset.UtcNow);

    private static IReadOnlyList<string> DiscoverPipes() =>
        Directory.EnumerateFiles(@"\\.\pipe\", "codex-app-tools-*")
            .Select(Path.GetFileName).Where(n => n is not null).Cast<string>().ToArray();

    private static async Task<Stream> ConnectAsync(string name, CancellationToken cancellationToken)
    {
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        try { await pipe.ConnectAsync(cancellationToken); return pipe; }
        catch { pipe.Dispose(); throw; }
    }
}

/// <summary>Small, bounded, read-only protocol surface, independently testable with a duplex stream.</summary>
public static class AppToolsCatalogProtocol
{
    public const int MaxFrameBytes = 8 * 1024 * 1024;

    public static async Task ProbeAsync(Stream stream, CancellationToken cancellationToken)
    {
        // id is only JSON-RPC correlation. It is not a chat, tool-call, turn, or caller ID.
        var body = Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\",\"params\":{\"threadStartKind\":\"all\"}}");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(body, cancellationToken);
        await stream.FlushAsync(cancellationToken);
        await stream.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length is 0 or > MaxFrameBytes) throw new InvalidDataException("Unsupported frame size.");
        var payload = new byte[(int)length];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 64 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("jsonrpc", out var version) || version.ValueKind != JsonValueKind.String || version.GetString() != "2.0" ||
            !root.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number || !id.TryGetInt32(out var idValue) || idValue != 1 ||
            root.TryGetProperty("error", out _) ||
            !root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Unsupported catalog envelope.");
        var found = false;
        foreach (var tool in tools.EnumerateArray())
        {
            if (tool.ValueKind != JsonValueKind.Object ||
                !tool.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Unsupported catalog entry.");
            if (name.GetString() != "list_threads") continue;
            if (!tool.TryGetProperty("namespace", out var ns) || ns.ValueKind != JsonValueKind.String || ns.GetString() != "codex_app" ||
                !tool.TryGetProperty("inputSchema", out var schema) || schema.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Unsupported thread catalog entry.");
            found = true;
        }
        if (!found) throw new InvalidDataException("Thread listing is absent from the catalog.");
        // A catalog entry never proves standalone authorization or freshness of chat status.
    }
}
