using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SaruCodex.Core.Updates;

public sealed record UpdatePackageFile(string Path, long Bytes, string Sha256);
public sealed record UpdatePackageManifest(int SchemaVersion, string Version, IReadOnlyList<UpdatePackageFile> Files);
public sealed record StagedUpdate(string Directory, UpdatePackageManifest Manifest);

/// <summary>Validates the archive against the published release digest before writing installation files.</summary>
public static class UpdatePackage
{
    public const string ManifestName = "SaruCodex.update.json";
    public const int MaxEntries = 2048;
    public const int MaxManifestBytes = 1024 * 1024;
    public const long MaxFileBytes = 256L * 1024 * 1024;
    public const long MaxExpandedBytes = 1024L * 1024 * 1024;
    public const string HelperRelativePath = "updater/SaruCodex.Updater.exe";
    private static readonly string[] RequiredFiles = ["SaruCodex.exe", "SaruCodex.dll", "SaruCodex.Core.dll",
        "SaruCodex.deps.json", "SaruCodex.runtimeconfig.json", "hostfxr.dll", "hostpolicy.dll", "coreclr.dll", HelperRelativePath];

    public static Task<StagedUpdate> StageAsync(string archivePath, string stageDirectory, Version expectedVersion,
        string expectedDigest, CancellationToken token) => Task.Run(() => Stage(archivePath, stageDirectory, expectedVersion, expectedDigest, token), token);

    private static StagedUpdate Stage(string archivePath, string stageDirectory, Version expectedVersion, string expectedDigest, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        UpdatePaths.CheckExistingPath(archivePath);
        string stage = UpdatePaths.DirectoryPath(stageDirectory);
        if (Directory.Exists(stage) || File.Exists(stage)) throw Fail("展開先が既に存在します。更新を確認し直してください。");
        UpdatePaths.CheckExistingPath(stage);
        try
        {
            using var input = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length > GithubUpdateClient.MaxPackageBytes || !ValidDigest(expectedDigest)
                || !DigestMatches(Hash(input, token), expectedDigest)) throw Fail("更新ZIPのSHA-256を再確認できません。");
            input.Position = 0;
            using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.Entries.Count is < 2 or > MaxEntries) throw Fail("更新ZIPのファイル数が不正です。");
            var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            long expanded = 0;
            foreach (var entry in zip.Entries)
            {
                token.ThrowIfCancellationRequested();
                UpdatePaths.ValidatePackagePath(entry.FullName, allowManifest: true);
                int unixType = (entry.ExternalAttributes >> 16) & 0xF000;
                if ((unixType != 0 && unixType != 0x8000) || (entry.ExternalAttributes & 0x410) != 0)
                    throw Fail("更新ZIPにリンクまたは特殊なファイルが含まれています。");
                if (!entries.TryAdd(entry.FullName, entry)) throw Fail("更新ZIPのファイル名が重複しています。");
                if (entry.Length < 0 || entry.Length > MaxFileBytes || (expanded += entry.Length) > MaxExpandedBytes)
                    throw Fail("更新ZIPの展開サイズが上限を超えています。");
            }
            if (!entries.TryGetValue(ManifestName, out var manifestEntry) || manifestEntry.Length > MaxManifestBytes)
                throw Fail("更新ZIPの配布ファイル一覧がありません。");
            byte[] manifestBytes;
            using (var stream = manifestEntry.Open()) manifestBytes = ReadBounded(stream, MaxManifestBytes, token);
            var manifest = ParseManifest(manifestBytes);
            if (manifest.Version != expectedVersion.ToString()) throw Fail("更新ZIPのバージョンが公開情報と一致しません。");
            if (entries.Count != manifest.Files.Count + 1) throw Fail("更新ZIPに配布一覧外のファイルが含まれています。");
            foreach (var file in manifest.Files)
                if (!entries.TryGetValue(file.Path, out var entry) || entry.FullName != file.Path || entry.Length != file.Bytes)
                    throw Fail("更新ZIPと配布ファイル一覧が一致しません。");

            Directory.CreateDirectory(stage);
            foreach (var file in manifest.Files)
            {
                token.ThrowIfCancellationRequested();
                string destination = UpdatePaths.Child(stage, file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                UpdatePaths.CheckExistingPath(destination);
                using var content = entries[file.Path].Open();
                using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                CopyVerified(content, output, file, token);
                output.Flush(flushToDisk: true);
            }
            File.WriteAllBytes(UpdatePaths.Child(stage, ManifestName), manifestBytes);
            return new StagedUpdate(stage, manifest);
        }
        catch (IntegrationException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
        { throw Fail("更新ZIPを安全に展開できません。ファイル形式・空き容量・アクセス権を確認してください。"); }
    }

    public static UpdatePackageManifest ReadManifest(string directory)
    {
        string path = UpdatePaths.Child(UpdatePaths.DirectoryPath(directory), ManifestName);
        UpdatePaths.CheckExistingPath(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ParseManifest(ReadBounded(stream, MaxManifestBytes, CancellationToken.None));
    }

    public static UpdatePackageManifest ParseManifest(byte[] bytes)
    {
        if (bytes.Length > MaxManifestBytes) throw Fail("配布ファイル一覧が大きすぎます。");
        UpdatePackageManifest? manifest;
        try { manifest = JsonSerializer.Deserialize<UpdatePackageManifest>(bytes, JsonOptions); }
        catch (JsonException) { throw Fail("配布ファイル一覧の形式が未対応です。"); }
        if (manifest is null || manifest.SchemaVersion != 1 || !Version.TryParse(manifest.Version, out var version)
            || version.Build < 0 || version.Revision >= 0 || version.ToString() != manifest.Version
            || manifest.Files is null || manifest.Files.Count is < 1 or >= MaxEntries)
            throw Fail("配布ファイル一覧の形式が未対応です。");
        long total = 0;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            if (file is null) throw Fail("配布ファイル一覧の形式が未対応です。");
            UpdatePaths.ValidatePackagePath(file.Path);
            if (!paths.Add(file.Path) || file.Bytes < 1 || file.Bytes > MaxFileBytes || !ValidDigest(file.Sha256)
                || (total += file.Bytes) > MaxExpandedBytes) throw Fail("配布ファイル一覧の名前・サイズ・SHA-256が不正です。");
        }
        if (RequiredFiles.Any(path => !manifest.Files.Any(file => file.Path == path)))
            throw Fail("起動に必要な配布ファイルが不足しています。");
        return manifest;
    }

    public static void VerifyStaged(StagedUpdate staged, CancellationToken token)
    {
        var actual = ReadManifest(staged.Directory);
        if (actual.Version != staged.Manifest.Version || !actual.Files.SequenceEqual(staged.Manifest.Files))
            throw Fail("展開済みの配布ファイル一覧が変更されました。");
        foreach (var file in actual.Files)
        {
            token.ThrowIfCancellationRequested();
            string path = UpdatePaths.Child(staged.Directory, file.Path);
            UpdatePaths.CheckExistingPath(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != file.Bytes || !DigestMatches(Hash(stream, token), file.Sha256))
                throw Fail("展開済みの更新ファイルが変更されました。");
        }
    }

    internal static void CopyVerified(Stream input, Stream output, UpdatePackageFile file, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536]; long total = 0; int count;
        while ((count = input.Read(buffer)) != 0)
        {
            token.ThrowIfCancellationRequested();
            total += count;
            if (total > file.Bytes || total > MaxFileBytes) throw Fail("更新ファイルの展開サイズが不正です。");
            hash.AppendData(buffer, 0, count); output.Write(buffer, 0, count);
        }
        if (total != file.Bytes || !DigestMatches(hash.GetHashAndReset(), file.Sha256))
            throw Fail("更新ファイルのSHA-256が一致しません。");
    }

    internal static byte[] Hash(Stream stream, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536]; int count;
        while ((count = stream.Read(buffer)) > 0) { token.ThrowIfCancellationRequested(); hash.AppendData(buffer, 0, count); }
        return hash.GetHashAndReset();
    }
    internal static byte[] ReadBounded(Stream stream, int limit, CancellationToken token)
    {
        using var output = new MemoryStream(); byte[] buffer = new byte[16384]; int count;
        while ((count = stream.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            if (output.Length + count > limit) throw Fail("更新情報が大きすぎます。");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }
    internal static bool ValidDigest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    internal static bool DigestMatches(byte[] bytes, string digest) => ValidDigest(digest)
        && CryptographicOperations.FixedTimeEquals(bytes, Convert.FromHexString(digest));
    internal static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow, MaxDepth = 16 };
    internal static IntegrationException Fail(string message) => new(message);
}

internal static partial class UpdatePaths
{
    public static string DirectoryPath(string path)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (full == Path.TrimEndingDirectorySeparator(Path.GetPathRoot(full)!) || !Path.IsPathFullyQualified(full))
            throw UpdatePackage.Fail("更新フォルダーが不正です。");
        return full;
    }

    public static string Child(string root, string relative)
    {
        ValidatePackagePath(relative, allowManifest: true);
        string full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(DirectoryPath(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw UpdatePackage.Fail("配布ファイルの保存先が不正です。");
        return full;
    }

    public static void ValidatePackagePath(string? path, bool allowManifest = false)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 180 || path.Contains('\\') || path.Contains(':') || path.StartsWith('/')
            || !SafeName().IsMatch(path)) throw UpdatePackage.Fail("更新ZIPのファイル名が不正です。");
        var parts = path.Split('/');
        if (parts.Any(part => part.Length == 0 || part is "." or ".." || part.EndsWith('.') || ReservedName().IsMatch(part)))
            throw UpdatePackage.Fail("更新ZIPのパスが不正です。");
        bool allowed = path == UpdatePackage.HelperRelativePath
            || (parts.Length == 1 && (path.EndsWith(".dll", StringComparison.Ordinal)
                || path is "SaruCodex.exe" or "createdump.exe" or "SaruCodex.deps.json" or "SaruCodex.runtimeconfig.json"))
            || (parts.Length == 2 && CultureName().IsMatch(parts[0]) && parts[1].EndsWith(".resources.dll", StringComparison.Ordinal))
            || (allowManifest && path == UpdatePackage.ManifestName);
        if (!allowed) throw UpdatePackage.Fail("更新ZIPに配布対象外のファイルが含まれています。");
    }

    public static void CheckExistingPath(string path)
    {
        string? current = Path.GetFullPath(path);
        while (current is not null)
        {
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw UpdatePackage.Fail("リンクを含むフォルダーでは更新できません。");
            current = Path.GetDirectoryName(current);
        }
    }
    [GeneratedRegex("^[A-Za-z0-9_./-]+$", RegexOptions.CultureInvariant)] private static partial Regex SafeName();
    [GeneratedRegex("^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(?:\\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex ReservedName();
    [GeneratedRegex("^[a-z]{2,3}(?:-[A-Za-z0-9]{2,8}){0,2}$", RegexOptions.CultureInvariant)] private static partial Regex CultureName();
}
