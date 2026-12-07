using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SaruCodex.Core.Updates;

public sealed record UpdateOffer(Version Version, long Bytes, string Digest, Uri DownloadUri, Uri ChecksumUri, string FileName);
public sealed record UpdateCheck(bool HasPublishedReleases, UpdateOffer? Offer);

/// <summary>Manual, unauthenticated stable-release updates for this repository only.</summary>
public sealed class GithubUpdateClient : IDisposable
{
    public const long MaxPackageBytes = 512L * 1024 * 1024;
    public const int MaxMetadataBytes = 4 * 1024 * 1024;
    public const int MaxChecksumBytes = 64 * 1024;
    private const string Repository = "https://github.com/sarulab-ou/SaruCodex";
    private const string Api = "https://api.github.com/repos/sarulab-ou/SaruCodex/releases?per_page=100";
    private readonly HttpClient client;

    public GithubUpdateClient(HttpMessageHandler? handler = null)
    {
        client = new HttpClient(handler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseDefaultCredentials = false,
            UseCookies = false
        }, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SaruCodex-Updater/0.1");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
    }

    public async Task<UpdateCheck> CheckAsync(Version current, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(current);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            Version? newestVersion = null;
            JsonElement newest = default;
            for (int page = 1; page <= 5; page++)
            {
                using var response = await SendAsync(new Uri(Api + (page == 1 ? "" : "&page=" + page)), metadata: true, deadline.Token);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    if (page == 1) return new UpdateCheck(false, null);
                    throw Failure("公開リリースの続きを取得できません。時間を置いて再試行してください。");
                }
                EnsureSuccess(response);
                byte[] bytes = await ReadBoundedAsync(response, MaxMetadataBytes, deadline.Token);
                using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
                if (document.RootElement.ValueKind != JsonValueKind.Array) throw Failure("GitHubの更新情報の形式に対応していません。");
                foreach (var release in document.RootElement.EnumerateArray())
                {
                    if (release.ValueKind != JsonValueKind.Object || !TryBoolean(release, "draft", out bool draft)
                        || !TryBoolean(release, "prerelease", out bool preview)) throw Failure("GitHubの更新情報の形式に対応していません。");
                    if (draft || preview) continue;
                    if (!release.TryGetProperty("published_at", out var published) || published.ValueKind == JsonValueKind.Null) continue;
                    if (published.ValueKind != JsonValueKind.String || !DateTimeOffset.TryParse(published.GetString(), CultureInfo.InvariantCulture,
                            DateTimeStyles.RoundtripKind, out _)) throw Failure("GitHubの公開日時を確認できません。");
                    var tag = String(release, "tag_name");
                    if (!TryStableVersion(tag, out var version)) continue;
                    if (newestVersion is null || version > newestVersion) { newestVersion = version; newest = release.Clone(); }
                }
                if (document.RootElement.GetArrayLength() < 100) break;
                if (page == 5) throw Failure("公開リリースの件数が上限を超えました。GitHubのリリースページを確認してください。");
            }
            if (newestVersion is null) return new UpdateCheck(false, null);
            var normalizedCurrent = new Version(current.Major, current.Minor, Math.Max(0, current.Build));
            if (newestVersion <= normalizedCurrent) return new UpdateCheck(true, null);
            return new UpdateCheck(true, ParseOffer(newest, newestVersion));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw Failure("更新の確認がタイムアウトしました。通信環境を確認してください。"); }
        catch (HttpRequestException) { throw Failure("GitHubに接続できません。通信環境を確認して再試行してください。"); }
        catch (JsonException) { throw Failure("GitHubの更新情報を読み取れません。時間を置いて再試行してください。"); }
        catch (IOException) { throw Failure("GitHubから更新情報を受信できません。再試行してください。"); }
    }

    public async Task<string> DownloadAsync(UpdateOffer offer, string targetDirectory, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        ValidateOffer(offer);
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        string? partial = null;
        bool partialCreated = false;
        try
        {
            using (var checksums = await SendAsync(offer.ChecksumUri, metadata: false, deadline.Token))
            {
                EnsureSuccess(checksums);
                var text = new UTF8Encoding(false, true).GetString(await ReadBoundedAsync(checksums, MaxChecksumBytes, deadline.Token));
                VerifyChecksumManifest(offer, text);
            }
            string directory = PrepareDirectory(targetDirectory);
            string final = Path.Combine(directory, offer.FileName);
            if (File.Exists(final)) throw Failure("同じ名前の更新ファイルが既にあります。別の一時フォルダーで再試行してください。");
            using var response = await SendAsync(offer.DownloadUri, metadata: false, deadline.Token);
            EnsureSuccess(response);
            if (response.Content.Headers.ContentLength is long declared && declared != offer.Bytes)
                throw Failure("更新ファイルのサイズが公開情報と一致しません。");
            partial = Path.Combine(directory, ".sarucodex-" + Guid.NewGuid().ToString("N") + ".partial");
            await using (var input = await response.Content.ReadAsStreamAsync(deadline.Token))
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                partialCreated = true;
                await VerifyStreamAsync(offer, input, output, progress, deadline.Token);
                await output.FlushAsync(deadline.Token);
            }
            deadline.Token.ThrowIfCancellationRequested();
            File.Move(partial, final, overwrite: false);
            partial = null;
            progress?.Report(100);
            return final;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw Failure("更新ファイルの取得がタイムアウトしました。再試行してください。"); }
        catch (HttpRequestException) { throw Failure("更新ファイルを取得できません。通信環境を確認してください。"); }
        catch (DecoderFallbackException) { throw Failure("更新ファイルの検証情報を読み取れません。"); }
        catch (UnauthorizedAccessException) { throw Failure("更新ファイルの保存先へ書き込めません。"); }
        catch (IOException) { throw Failure("更新ファイルを保存または読み取りできません。空き容量と保存先を確認してください。"); }
        finally
        {
            // Only our CreateNew staging file is removed; no recursive cleanup or foreign files.
            if (partialCreated && partial is not null) try { File.Delete(partial); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public async Task VerifyDownloadedAsync(UpdateOffer offer, string path, CancellationToken cancellationToken)
    {
        ValidateOffer(offer);
        try
        {
            if (!string.Equals(Path.GetFileName(path), offer.FileName, StringComparison.Ordinal)
                || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw Failure("更新ファイルの保存先が不正です。");
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            await VerifyStreamAsync(offer, stream, null, null, cancellationToken);
        }
        catch (UnauthorizedAccessException) { throw Failure("更新ファイルを再検証できません。"); }
        catch (IOException) { throw Failure("更新ファイルを再検証できません。再ダウンロードしてください。"); }
    }

    private static async Task VerifyStreamAsync(UpdateOffer offer, Stream input, Stream? output, IProgress<int>? progress, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536]; byte[] prefix = new byte[4]; int prefixLength = 0; long total = 0; int previous = -1;
        int count;
        while ((count = await input.ReadAsync(buffer, token)) > 0)
        {
            total += count;
            if (total > offer.Bytes || total > MaxPackageBytes) throw Failure("更新ファイルのサイズが公開情報と一致しません。");
            for (int index = 0; index < count && prefixLength < prefix.Length; index++) prefix[prefixLength++] = buffer[index];
            hash.AppendData(buffer, 0, count);
            if (output is not null) await output.WriteAsync(buffer.AsMemory(0, count), token);
            int percent = (int)(total * 100 / offer.Bytes);
            if (percent != previous) { previous = percent; progress?.Report(Math.Min(99, percent)); }
        }
        if (total != offer.Bytes || prefixLength != 4 || !prefix.AsSpan().SequenceEqual("PK\x03\x04"u8)
            || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(offer.Digest)))
            throw Failure("更新ファイルのSHA-256または形式が一致しません。更新は開始しません。");
    }

    private static UpdateOffer ParseOffer(JsonElement release, Version version)
    {
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            throw Failure("最新版の更新ファイルが公開されていません。");
        string filename = FileName(version);
        var package = UniqueAsset(assets, filename);
        var checksum = UniqueAsset(assets, "SHA256SUMS.txt");
        if (!package.TryGetProperty("size", out var size) || size.ValueKind != JsonValueKind.Number || !size.TryGetInt64(out long bytes)
            || !checksum.TryGetProperty("size", out var checksumSize) || checksumSize.ValueKind != JsonValueKind.Number || !checksumSize.TryGetInt64(out long checksumBytes)
            || checksumBytes is <= 0 or > MaxChecksumBytes) throw Failure("更新ファイルのサイズを確認できません。");
        string digest = String(package, "digest");
        if (!digest.StartsWith("sha256:", StringComparison.Ordinal)) throw Failure("GitHubのSHA-256情報がありません。更新は開始できません。");
        if (!Uri.TryCreate(String(package, "browser_download_url"), UriKind.Absolute, out var download)
            || !Uri.TryCreate(String(checksum, "browser_download_url"), UriKind.Absolute, out var checksums))
            throw Failure("更新ファイルの取得先が不正です。");
        var offer = new UpdateOffer(version, bytes, digest[7..].ToLowerInvariant(), download, checksums, filename);
        ValidateOffer(offer);
        return offer;
    }

    private static JsonElement UniqueAsset(JsonElement assets, string filename)
    {
        JsonElement found = default; int matches = 0;
        foreach (var asset in assets.EnumerateArray())
            if (asset.ValueKind == JsonValueKind.Object && String(asset, "name") == filename) { found = asset; matches++; }
        if (matches != 1) throw Failure("最新版の更新ファイル一式が揃っていないか重複しています。時間を置いて再試行してください。");
        return found;
    }

    private static void ValidateOffer(UpdateOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        if (offer.Version is null || offer.Version.Build < 0 || offer.Version.Revision >= 0 || offer.Bytes is < 4 or > MaxPackageBytes
            || offer.Digest is null || offer.Digest.Length != 64 || !offer.Digest.All(Uri.IsHexDigit)
            || offer.FileName != FileName(offer.Version) || offer.DownloadUri is null || offer.ChecksumUri is null
            || !offer.DownloadUri.IsAbsoluteUri || !offer.ChecksumUri.IsAbsoluteUri
            || offer.DownloadUri.AbsoluteUri != AssetBase(offer.Version) + offer.FileName
            || offer.ChecksumUri.AbsoluteUri != AssetBase(offer.Version) + "SHA256SUMS.txt")
            throw Failure("更新ファイルの公開情報を検証できません。更新を確認し直してください。");
    }

    private static void VerifyChecksumManifest(UpdateOffer offer, string text)
    {
        var matches = new List<string>();
        foreach (var line in text.Split('\n'))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[1].TrimStart('*') == offer.FileName) matches.Add(parts[0]);
        }
        if (matches.Count != 1 || !string.Equals(matches[0], offer.Digest, StringComparison.OrdinalIgnoreCase))
            throw Failure("SHA256SUMS.txtとGitHubのSHA-256が一致しません。更新は開始しません。");
    }

    private async Task<HttpResponseMessage> SendAsync(Uri initial, bool metadata, CancellationToken token)
    {
        Uri current = initial;
        for (int redirect = 0; redirect <= 5; redirect++)
        {
            if (!Allowed(current, initial, metadata)) throw Failure("更新ファイルが許可されていない取得先へ転送されました。");
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
            var location = response.Headers.Location;
            response.Dispose();
            if (location is null) throw Failure("GitHubからの転送先を確認できません。");
            current = location.IsAbsoluteUri ? location : new Uri(current, location);
        }
        throw Failure("GitHubからの転送回数が上限を超えました。");
    }

    private static bool Allowed(Uri uri, Uri initial, bool metadata)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0) return false;
        if (metadata) return uri.AbsoluteUri == initial.AbsoluteUri;
        if (uri.Host == "github.com") return uri.AbsoluteUri == initial.AbsoluteUri;
        return uri.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com";
    }

    private static void EnsureSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode && response.StatusCode == HttpStatusCode.OK) return;
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            throw Failure("GitHubへのアクセスが制限されています。時間を置いて再試行してください。");
        throw Failure("GitHubの公開更新情報またはファイルを取得できません。時間を置いて再試行してください。");
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, int limit, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > limit) throw Failure("GitHubからの応答が大きすぎます。");
        await using var input = await response.Content.ReadAsStreamAsync(token);
        using var output = new MemoryStream();
        byte[] buffer = new byte[16384]; int count;
        while ((count = await input.ReadAsync(buffer, token)) > 0)
        {
            if (output.Length + count > limit) throw Failure("GitHubからの応答が大きすぎます。");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    private static string PrepareDirectory(string target)
    {
        string path = Path.GetFullPath(target);
        if (Path.GetPathRoot(path) == path) throw Failure("更新用の専用フォルダーを指定してください。");
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
            if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0) throw Failure("リンクを含む保存先には更新ファイルを保存できません。");
        Directory.CreateDirectory(path);
        return path;
    }
    private static bool TryStableVersion(string tag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (!tag.StartsWith('v') || !Version.TryParse(tag[1..], out var parsed) || parsed.Build < 0 || parsed.Revision >= 0
            || tag != "v" + parsed) return false;
        version = parsed; return true;
    }
    private static bool TryBoolean(JsonElement element, string property, out bool value)
    {
        value = false;
        if (!element.TryGetProperty(property, out var item) || item.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        value = item.GetBoolean(); return true;
    }
    private static string String(JsonElement element, string property) => element.TryGetProperty(property, out var item) && item.ValueKind == JsonValueKind.String
        ? item.GetString()! : "";
    private static string FileName(Version version) => $"SaruCodex_{version}_win-x64.zip";
    private static string AssetBase(Version version) => $"{Repository}/releases/download/v{version}/";
    private static IntegrationException Failure(string message) => new(message);
    public void Dispose() => client.Dispose();
}
