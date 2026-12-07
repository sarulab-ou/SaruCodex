using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using SaruCodex.Core;
using SaruCodex.Core.Updates;

namespace SaruCodex.Tests;

internal static class UpdateTests
{
    private static readonly byte[] Package = Encoding.UTF8.GetBytes("PK\u0003\u0004 synthetic ZIP download fixture - never executed");
    private static readonly string Digest = Convert.ToHexString(SHA256.HashData(Package)).ToLowerInvariant();
    private static readonly Version Current = new(0, 1, 0);

    public static void Register(Action<string, Func<Task>> add)
    {
        UpdatePackageTests.Register(add);
        UpdateInstallationTests.Register(add);
        add("update checks distinguish unpublished from up-to-date", async () =>
        {
            using var empty = Client(_ => Json("[]"));
            var missing = await empty.CheckAsync(Current, CancellationToken.None);
            Program.Check(!missing.HasPublishedReleases && missing.Offer is null);
            using var notFound = Client(_ => new(HttpStatusCode.NotFound));
            Program.Check(!(await notFound.CheckAsync(Current, CancellationToken.None)).HasPublishedReleases);
            using var current = Client(_ => Releases(Release("0.1.0")));
            var latest = await current.CheckAsync(new Version(0, 1, 0, 0), CancellationToken.None);
            Program.Check(latest.HasPublishedReleases && latest.Offer is null);
        });
        add("update versions compare numerically and ignore unpublished prerelease malformed tags", async () =>
        {
            var preview = Release("99.0.0"); preview["prerelease"] = true;
            var draft = Release("98.0.0"); draft["draft"] = true;
            var unpublished = Release("97.0.0"); unpublished["published_at"] = null;
            var malformed = Release("96.0.0"); malformed["tag_name"] = "v096.0.0";
            var semverPreview = Release("95.0.0"); semverPreview["tag_name"] = "v95.0.0-beta.1";
            using var client = Client(_ => Releases(Release("0.1.9"), Release("0.1.20"), Release("0.1.10"), preview, draft, unpublished, malformed, semverPreview));
            Program.Equal(new Version(0, 1, 20), (await client.CheckAsync(Current, CancellationToken.None)).Offer!.Version);
        });
        add("update metadata is paged before declaring no stable release", async () =>
        {
            int calls = 0;
            using var client = Client(_ =>
            {
                calls++;
                if (calls > 1) return Releases(Release("0.1.1"));
                return Releases(Enumerable.Range(0, 100).Select(_ => { var r = Release("9.0.0"); r["prerelease"] = true; return r; }).ToArray());
            });
            Program.Equal(new Version(0, 1, 1), (await client.CheckAsync(Current, CancellationToken.None)).Offer!.Version);
            Program.Equal(2, calls);
        });
        add("update checks reject broken metadata HTTP errors and oversized responses", async () =>
        {
            foreach (var response in new Func<HttpResponseMessage>[] {
                () => Json("{}"), () => Json("[null]"), () => Json("[{}]"), () => Json("{"),
                () => new(HttpStatusCode.Forbidden), () => new(HttpStatusCode.TooManyRequests), () => new(HttpStatusCode.InternalServerError),
                () => { var r = Json("[]"); r.Content.Headers.ContentLength = GithubUpdateClient.MaxMetadataBytes + 1; return r; }
            })
            {
                using var client = Client(_ => response());
                await Program.Throws<IntegrationException>(() => client.CheckAsync(Current, CancellationToken.None));
            }
        });
        add("update checks enforce exact repository tag filenames digests and size bounds", async () =>
        {
            foreach (var mutation in new Action<JsonObject>[] {
                r => Asset(r, 0)["browser_download_url"] = "https://github.com/other/project/releases/download/v0.1.1/SaruCodex_0.1.1_win-x64.zip",
                r => Asset(r, 0)["browser_download_url"] = "http://github.com/sarulab-ou/SaruCodex/releases/download/v0.1.1/SaruCodex_0.1.1_win-x64.zip",
                r => Asset(r, 0)["browser_download_url"] = "https://user:password@github.com/sarulab-ou/SaruCodex/releases/download/v0.1.1/SaruCodex_0.1.1_win-x64.zip",
                r => Asset(r, 0)["name"] = "SaruCodex_0.1.1_x64-setup.exe",
                r => Asset(r, 0)["name"] = "other.exe",
                r => Asset(r, 0)["size"] = GithubUpdateClient.MaxPackageBytes + 1,
                r => Asset(r, 0)["size"] = 0,
                r => Asset(r, 0)["size"] = "wrong-type",
                r => Asset(r, 0)["digest"] = null,
                r => Asset(r, 0)["digest"] = "sha256:not-a-hash",
                r => Asset(r, 1)["size"] = GithubUpdateClient.MaxChecksumBytes + 1,
                r => ((JsonArray)r["assets"]!).Add(Asset(r, 0).DeepClone()),
                r => ((JsonArray)r["assets"]!).RemoveAt(1)
            })
            {
                var release = Release("0.1.1"); mutation(release);
                using var client = Client(_ => Releases(release));
                await Program.Throws<IntegrationException>(() => client.CheckAsync(Current, CancellationToken.None));
            }
        });
        add("update downloads validate both hashes exact length and ZIP prefix", async () =>
        {
            using var fixture = new Temp(); var offer = Offer(); var percents = new List<int>();
            using var client = Client(req => req.RequestUri!.AbsolutePath.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal)
                ? Json(Checksums(offer)) : Binary(Package));
            var path = await client.DownloadAsync(offer, fixture.Root, new InlineProgress(percents.Add), CancellationToken.None);
            Program.Equal(Path.Combine(fixture.Root, offer.FileName), path);
            var downloaded = await File.ReadAllBytesAsync(path);
            Program.Check(Package.SequenceEqual(downloaded));
            Program.Equal(100, percents[^1]); Program.Check(!Directory.GetFiles(fixture.Root, "*.partial").Any());
            await client.VerifyDownloadedAsync(offer, path, CancellationToken.None);
            await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes("PK\u0003\u0004 changed"));
            await Program.Throws<IntegrationException>(() => client.VerifyDownloadedAsync(offer, path, CancellationToken.None));
        });
        add("update download refuses checksum missing duplicate mismatch before fetching ZIP", async () =>
        {
            foreach (var checksums in new[] { "", "0" + Checksums(Offer())[1..], Checksums(Offer()) + Checksums(Offer()), Digest + "  wrong.exe" })
            {
                using var fixture = new Temp(); int requests = 0;
                using var client = Client(_ => { requests++; return Json(checksums); });
                await Program.Throws<IntegrationException>(() => client.DownloadAsync(Offer(), fixture.Root, null, CancellationToken.None));
                Program.Equal(1, requests); Program.Equal(0, Directory.GetFiles(fixture.Root).Length);
            }
        });
        add("update download removes partial on truncated oversized corrupt or non-ZIP bytes", async () =>
        {
            foreach (var bytes in new[] { Package[..^1], Package.Concat(new byte[] { 1 }).ToArray(), Package.Select(b => (byte)(b ^ 1)).ToArray(), Encoding.UTF8.GetBytes("not ZIP") })
            {
                using var fixture = new Temp(); var offer = Offer();
                if (bytes.AsSpan().StartsWith("not"u8)) offer = offer with { Bytes = bytes.Length, Digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() };
                using var client = Client(req => req.RequestUri!.AbsolutePath.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal) ? Json(Checksums(offer)) : Binary(bytes, length: offer.Bytes));
                await Program.Throws<IntegrationException>(() => client.DownloadAsync(offer, fixture.Root, null, CancellationToken.None));
                Program.Equal(0, Directory.GetFiles(fixture.Root).Length);
            }
        });
        add("update download never overwrites an existing ZIP", async () =>
        {
            using var fixture = new Temp(); var offer = Offer(); var path = Path.Combine(fixture.Root, offer.FileName);
            await File.WriteAllTextAsync(path, "preserve me");
            using var client = Client(_ => Json(Checksums(offer)));
            await Program.Throws<IntegrationException>(() => client.DownloadAsync(offer, fixture.Root, null, CancellationToken.None));
            Program.Equal("preserve me", await File.ReadAllTextAsync(path));
        });
        add("update public offer is revalidated before any network or write", async () =>
        {
            using var fixture = new Temp(); int requests = 0;
            using var client = Client(_ => { requests++; return Json(""); });
            foreach (var offer in new[] { Offer() with { FileName = "../escape.exe" }, Offer() with { DownloadUri = new Uri("relative", UriKind.Relative) }, Offer() with { Digest = "bad" }, Offer() with { Version = new Version(0, 1) } })
                await Program.Throws<IntegrationException>(() => client.DownloadAsync(offer, fixture.Root, null, CancellationToken.None));
            Program.Equal(0, requests); Program.Equal(0, Directory.GetFiles(fixture.Root).Length);
        });
        add("update redirect permits Github CDN but rejects foreign HTTP credentials and port", async () =>
        {
            foreach (var location in new[] { "https://evil.invalid/payload", "http://release-assets.githubusercontent.com/payload", "https://user@release-assets.githubusercontent.com/payload", "https://release-assets.githubusercontent.com:444/payload", "https://github.com/other/project", "https://release-assets.githubusercontent.com/payload#fragment" })
            {
                using var fixture = new Temp(); int requests = 0;
                using var client = Client(_ => { requests++; return Redirect(location); });
                await Program.Throws<IntegrationException>(() => client.DownloadAsync(Offer(), fixture.Root, null, CancellationToken.None));
                Program.Equal(1, requests);
            }
            using var goodFixture = new Temp();
            using var good = Client(req => req.RequestUri!.Host == "github.com"
                ? Redirect("https://release-assets.githubusercontent.com" + (req.RequestUri.AbsolutePath.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal) ? "/checksum?signature=fixture" : "/package?signature=fixture"))
                : req.RequestUri.AbsolutePath == "/checksum" ? Json(Checksums(Offer())) : Binary(Package));
            Program.Check(File.Exists(await good.DownloadAsync(Offer(), goodFixture.Root, null, CancellationToken.None)));
        });
        add("update redirects are bounded and API redirects cannot change repository", async () =>
        {
            int requests = 0;
            using var loop = Client(req => { requests++; return Redirect(req.RequestUri!.AbsoluteUri); });
            await Program.Throws<IntegrationException>(() => loop.CheckAsync(Current, CancellationToken.None));
            Program.Equal(6, requests);
            using var foreign = Client(_ => Redirect("https://api.github.com/repos/other/repo/releases"));
            await Program.Throws<IntegrationException>(() => foreign.CheckAsync(Current, CancellationToken.None));
        });
        add("update cancellation propagates without creating a package", async () =>
        {
            using var fixture = new Temp(); using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            using var client = Client(_ => throw new InvalidOperationException("cancelled requests must not be sent"));
            await Program.Throws<OperationCanceledException>(() => client.CheckAsync(Current, cancelled.Token));
            await Program.Throws<OperationCanceledException>(() => client.DownloadAsync(Offer(), fixture.Root, null, cancelled.Token));
            Program.Equal(0, Directory.GetFiles(fixture.Root).Length);
        });
        add("update requests never include credentials or authorization", async () =>
        {
            using var client = Client(request =>
            {
                Program.Check(request.Headers.Authorization is null); Program.Check(!request.Headers.Contains("Cookie"));
                Program.Equal("", request.RequestUri!.UserInfo);
                Program.Check(request.Headers.UserAgent.ToString().StartsWith("SaruCodex-Updater/", StringComparison.Ordinal));
                return Releases(Release("0.1.0"));
            });
            await client.CheckAsync(Current, CancellationToken.None);
        });
    }

    private static UpdateOffer Offer(string version = "0.1.1") => new(new Version(version), Package.Length, Digest,
        new Uri($"https://github.com/sarulab-ou/SaruCodex/releases/download/v{version}/SaruCodex_{version}_win-x64.zip"),
        new Uri($"https://github.com/sarulab-ou/SaruCodex/releases/download/v{version}/SHA256SUMS.txt"), $"SaruCodex_{version}_win-x64.zip");
    private static string Checksums(UpdateOffer offer) => offer.Digest + "  " + offer.FileName + "\n";
    private static JsonObject Release(string version)
    {
        var offer = Offer(version);
        return new JsonObject
        {
            ["tag_name"] = "v" + version, ["draft"] = false, ["prerelease"] = false, ["published_at"] = "2026-12-07T00:00:00Z",
            ["assets"] = new JsonArray(
                new JsonObject { ["name"] = offer.FileName, ["browser_download_url"] = offer.DownloadUri.AbsoluteUri, ["size"] = offer.Bytes, ["digest"] = "sha256:" + Digest },
                new JsonObject { ["name"] = "SHA256SUMS.txt", ["browser_download_url"] = offer.ChecksumUri.AbsoluteUri, ["size"] = 200 })
        };
    }
    private static JsonObject Asset(JsonObject release, int index) => (JsonObject)((JsonArray)release["assets"]!)[index]!;
    private static HttpResponseMessage Releases(params JsonObject[] releases) => Json(new JsonArray(releases.Select(r => r.DeepClone()).ToArray()).ToJsonString());
    private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8) };
    private static HttpResponseMessage Binary(byte[] bytes, long? length = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        if (length is not null) response.Content.Headers.ContentLength = length;
        return response;
    }
    private static HttpResponseMessage Redirect(string url)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Redirect); response.Headers.Location = new Uri(url); return response;
    }
    private static GithubUpdateClient Client(Func<HttpRequestMessage, HttpResponseMessage> handler) => new(new MockHandler(handler));
    private sealed class MockHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        { cancellationToken.ThrowIfCancellationRequested(); return Task.FromResult(handler(request)); }
    }
    private sealed class InlineProgress(Action<int> report) : IProgress<int> { public void Report(int value) => report(value); }
    private sealed class Temp : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "SaruCodex.UpdateTests-" + Guid.NewGuid().ToString("N"));
        public Temp() => Directory.CreateDirectory(Root);
        public void Dispose()
        {
            var path = Path.GetFullPath(Root);
            if (!path.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(path).StartsWith("SaruCodex.UpdateTests-", StringComparison.Ordinal)) throw new InvalidOperationException("Unsafe cleanup path");
            Directory.Delete(path, recursive: true);
        }
    }
}
