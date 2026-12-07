using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using SaruCodex.Core;
using SaruCodex.Core.Live;

namespace SaruCodex.Tests;

internal static class LiveTests
{
    private const string ValidCatalog = """{"jsonrpc":"2.0","id":1,"result":{"tools":[{"name":"list_threads","namespace":"codex_app","inputSchema":{"type":"object"}}]}}""";

    public static void Register(Action<string, Func<Task>> add)
    {
        add("catalog protocol accepts fragmented length and JSON frames", async () =>
        {
            using var stream = new DuplexFixture(Frame(ValidCatalog), 1);
            await AppToolsCatalogProtocol.ProbeAsync(stream, CancellationToken.None);
            var written = stream.Writes.ToArray();
            Program.Equal(written.Length - 4, BinaryPrimitives.ReadInt32LittleEndian(written));
            using var request = JsonDocument.Parse(written.AsMemory(4));
            Program.Equal("tools/list", request.RootElement.GetProperty("method").GetString());
            Program.Check(!Encoding.UTF8.GetString(written).Contains("tools/call"));
            Program.Check(!Encoding.UTF8.GetString(written).Contains("threadId"));
        });
        add("successful catalog does not pretend live authorization", async () =>
        {
            var provider = Provider(() => new DuplexFixture(Frame(ValidCatalog)));
            var result = await provider.ReadAsync(CancellationToken.None);
            Program.Equal(ConnectionState.HistoryOnly, result.Connection);
            Program.Equal(0, result.Chats.Count);
        });
        add("catalog rejects changed envelope and tool schema safely", async () =>
        {
            foreach (var invalid in new[] {
                "[]", "null", "{}", ValidCatalog.Replace("\"id\":1", "\"id\":2"),
                ValidCatalog.Replace("\"2.0\"", "\"3.0\""), ValidCatalog.Replace("\"list_threads\"", "42"),
                ValidCatalog.Replace("\"codex_app\"", "\"other\""), ValidCatalog.Replace("{\"type\":\"object\"}", "null"),
                "{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{\"message\":\"denied\"}}", "{" })
            {
                var result = await Provider(() => new DuplexFixture(Frame(invalid))).ReadAsync(CancellationToken.None);
                Program.Equal(ConnectionState.Incompatible, result.Connection);
            }
        });
        add("zero oversized and negative frame lengths fail before allocation", async () =>
        {
            foreach (var length in new uint[] { 0, AppToolsCatalogProtocol.MaxFrameBytes + 1, uint.MaxValue })
            {
                var header = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(header, length);
                var result = await Provider(() => new DuplexFixture(header)).ReadAsync(CancellationToken.None);
                Program.Equal(ConnectionState.Incompatible, result.Connection);
            }
        });
        add("partial frame disconnect returns unavailable", async () =>
        {
            foreach (var bytes in new[] { Array.Empty<byte>(), new byte[] { 20, 0 }, new byte[] { 20, 0, 0, 0, 123 } })
            {
                var result = await Provider(() => new DuplexFixture(bytes)).ReadAsync(CancellationToken.None);
                Program.Equal(ConnectionState.Unavailable, result.Connection);
            }
        });
        add("no pipe and denied connection do not crash", async () =>
        {
            var absent = new DesktopLiveProvider(() => [], (_, _) => throw new Exception("must not connect"), TimeSpan.FromSeconds(1));
            Program.Equal(ConnectionState.Unavailable, (await absent.ReadAsync(CancellationToken.None)).Connection);
            var denied = new DesktopLiveProvider(() => ["fixture"], (_, _) => throw new UnauthorizedAccessException(), TimeSpan.FromSeconds(1));
            Program.Equal(ConnectionState.Unavailable, (await denied.ReadAsync(CancellationToken.None)).Connection);
        });
        add("timeout is bounded and does not report an active state", async () =>
        {
            var provider = new DesktopLiveProvider(() => ["fixture"], async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct); return Stream.Null;
            }, TimeSpan.FromMilliseconds(30));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var result = await provider.ReadAsync(CancellationToken.None);
            Program.Equal(ConnectionState.TimedOut, result.Connection); Program.Equal(0, result.Chats.Count);
            Program.Check(watch.Elapsed < TimeSpan.FromSeconds(3), "timeout exceeded budget");
        });
        add("caller cancellation propagates separately from timeout", async () =>
        {
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            await Program.Throws<OperationCanceledException>(() => Provider(() => Stream.Null).ReadAsync(cancelled.Token));
        });
        add("endpoint changes are rediscovered without cached pipe names", async () =>
        {
            var discovery = 0; var names = new List<string>();
            var provider = new DesktopLiveProvider(() => ["fixture-" + ++discovery], (name, _) =>
            {
                names.Add(name); return Task.FromResult<Stream>(new DuplexFixture(Frame(ValidCatalog)));
            }, TimeSpan.FromSeconds(1));
            await provider.ReadAsync(CancellationToken.None); await provider.ReadAsync(CancellationToken.None);
            Program.Equal(2, discovery); Program.Check(names.SequenceEqual(["fixture-1", "fixture-2"]));
        });
        add("stale pipe fallback and duplicate discovery are bounded", async () =>
        {
            var names = new List<string>();
            var provider = new DesktopLiveProvider(() => ["stale", "stale", "current"], (name, _) =>
            {
                names.Add(name); if (name == "stale") throw new IOException();
                return Task.FromResult<Stream>(new DuplexFixture(Frame(ValidCatalog)));
            }, TimeSpan.FromSeconds(1));
            Program.Equal(ConnectionState.HistoryOnly, (await provider.ReadAsync(CancellationToken.None)).Connection);
            Program.Check(names.SequenceEqual(["stale", "current"]));
        });
    }

    private static DesktopLiveProvider Provider(Func<Stream> stream) => new(() => ["fixture"], (_, _) => Task.FromResult(stream()), TimeSpan.FromSeconds(1));
    private static byte[] Frame(string payload)
    {
        var bytes = Encoding.UTF8.GetBytes(payload); var frame = new byte[bytes.Length + 4];
        BinaryPrimitives.WriteInt32LittleEndian(frame, bytes.Length); bytes.CopyTo(frame, 4); return frame;
    }

    private sealed class DuplexFixture(byte[] response, int chunk = int.MaxValue) : Stream
    {
        private readonly MemoryStream reads = new(response);
        public MemoryStream Writes { get; } = new();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => reads.Read(buffer, offset, Math.Min(chunk, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        { cancellationToken.ThrowIfCancellationRequested(); return reads.ReadAsync(buffer[..Math.Min(chunk, buffer.Length)], cancellationToken); }
        public override void Write(byte[] buffer, int offset, int count) => Writes.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => Writes.WriteAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) reads.Dispose(); base.Dispose(disposing); }
    }
}
