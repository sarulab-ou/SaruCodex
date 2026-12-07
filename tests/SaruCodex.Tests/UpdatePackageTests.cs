using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SaruCodex.Core;
using SaruCodex.Core.Updates;

namespace SaruCodex.Tests;

internal static class UpdatePackageTests
{
    private static readonly Version Version = new(0, 1, 1);
    private static readonly string[] Required = ["SaruCodex.exe", "SaruCodex.dll", "SaruCodex.Core.dll",
        "SaruCodex.deps.json", "SaruCodex.runtimeconfig.json", "hostfxr.dll", "hostpolicy.dll", "coreclr.dll", "updater/SaruCodex.Updater.exe"];

    public static void Register(Action<string, Func<Task>> add)
    {
        add("ZIP stages a verified manifest and every declared file without changing its archive", async () =>
        {
            using var fixture = new Fixture();
            var files = Files(); files.Add(new("ja/SaruCodex.resources.dll", Encoding.UTF8.GetBytes("localized fixture")));
            byte[] archive = Archive(files);
            var staged = await fixture.StageAsync(archive);
            Program.Equal(fixture.Stage, staged.Directory); Program.Equal(Version.ToString(), staged.Manifest.Version);
            Program.Equal(files.Count, staged.Manifest.Files.Count);
            foreach (var file in files)
            {
                var actual = await File.ReadAllBytesAsync(Path.Combine(staged.Directory, file.Path.Replace('/', Path.DirectorySeparatorChar)));
                Program.Check(file.Content.SequenceEqual(actual));
            }
            var actualArchive = await File.ReadAllBytesAsync(fixture.Zip); Program.Check(archive.SequenceEqual(actualArchive));
            Program.Equal(files.Count + 1, Directory.GetFiles(staged.Directory, "*", SearchOption.AllDirectories).Length);
            UpdatePackage.VerifyStaged(staged, CancellationToken.None);
        });
        add("ZIP rejects a wrong release hash version or occupied stage before overwriting files", async () =>
        {
            using var fixture = new Fixture(); byte[] archive = Archive(Files());
            await File.WriteAllBytesAsync(fixture.Zip, archive);
            await Program.Throws<IntegrationException>(() => UpdatePackage.StageAsync(fixture.Zip, fixture.Stage, Version, new string('0', 64), CancellationToken.None));
            Program.Check(!Directory.Exists(fixture.Stage));
            await Program.Throws<IntegrationException>(() => UpdatePackage.StageAsync(fixture.Zip, fixture.Stage, new Version(0, 1, 2), Hash(archive), CancellationToken.None));
            Program.Check(!Directory.Exists(fixture.Stage));
            Directory.CreateDirectory(fixture.Stage); string sentinel = Path.Combine(fixture.Stage, "preserve.txt"); await File.WriteAllTextAsync(sentinel, "original");
            await Program.Throws<IntegrationException>(() => UpdatePackage.StageAsync(fixture.Zip, fixture.Stage, Version, Hash(archive), CancellationToken.None));
            Program.Equal("original", await File.ReadAllTextAsync(sentinel));
        });
        add("ZIP rejects traversal rooted ADS reserved ambiguous and non-distribution paths", async () =>
        {
            foreach (string path in new[] { "../escape.dll", "/escape.dll", "C:/escape.dll", "nested\\escape.dll", "SaruCodex.dll:stream",
                "CON.dll", "dot./extra.dll", "nested//extra.dll", "settings.json", "credentials.json", "run.cmd", "updater/", "SaruCodex.dll." })
            {
                using var fixture = new Fixture(); var files = Files(); files.Add(new(path, [1]));
                await Program.Throws<IntegrationException>(() => fixture.StageAsync(Archive(files)));
                Program.Check(!Directory.Exists(fixture.Stage));
            }
        });
        add("ZIP rejects symlink reparse and directory entries without creating their targets", async () =>
        {
            foreach (int attributes in new[] { unchecked((int)0xA0000000), 0x400, 0x10 })
            {
                using var fixture = new Fixture(); var files = Files(); files.Add(new("Extra.dll", [1], attributes));
                await Program.Throws<IntegrationException>(() => fixture.StageAsync(Archive(files)));
                Program.Check(!Directory.Exists(fixture.Stage));
            }
        });
        add("ZIP requires one-to-one case-exact archive and manifest entries", async () =>
        {
            var valid = Files();
            var duplicate = valid.Concat([new Entry("SaruCodex.dll", [1])]).ToArray();
            var caseDuplicate = valid.Concat([new Entry("sarucodex.dll", [1])]).ToArray();
            var extra = valid.Concat([new Entry("extra.dll", [1])]).ToArray();
            var missing = valid.Where(file => file.Path != "SaruCodex.Core.dll").ToArray();
            var wrongCase = valid.Select(file => file.Path == "SaruCodex.Core.dll" ? file with { Path = "sarucodex.core.dll" } : file).ToArray();
            foreach (var entries in new[] { duplicate, caseDuplicate, extra, missing, wrongCase })
            {
                using var fixture = new Fixture();
                await Program.Throws<IntegrationException>(() => fixture.StageAsync(Archive(entries, Manifest(valid))));
                Program.Check(!Directory.Exists(fixture.Stage));
            }
        });
        add("ZIP manifest rejects unsupported versions extra fields duplicate paths and invalid sizes or digests", async () =>
        {
            foreach (var mutate in new Action<JsonObject>[] {
                json => json["SchemaVersion"] = 2, json => json["Version"] = "0.1.1.0", json => json["Version"] = "00.1.1",
                json => json["Files"] = null, json => json["Unexpected"] = true,
                json => ((JsonArray)json["Files"]!).Add(null),
                json => ((JsonObject)json["Files"]![0]!)["Bytes"] = 0,
                json => ((JsonObject)json["Files"]![0]!)["Bytes"] = UpdatePackage.MaxFileBytes + 1,
                json => ((JsonObject)json["Files"]![0]!)["Sha256"] = "sha256:invalid",
                json => ((JsonArray)json["Files"]!).Add(json["Files"]![0]!.DeepClone()),
                json => ((JsonObject)json["Files"]![0]!)["Path"] = "settings.json"
            })
            {
                var json = JsonNode.Parse(Manifest(Files()))!.AsObject(); mutate(json);
                await Program.Throws<IntegrationException>(() => Task.FromResult(UpdatePackage.ParseManifest(Encoding.UTF8.GetBytes(json.ToJsonString()))));
            }
        });
        add("ZIP manifest requires the app runtime and helper rather than accepting a partial package", async () =>
        {
            foreach (string missing in Required)
                await Program.Throws<IntegrationException>(() => Task.FromResult(UpdatePackage.ParseManifest(Manifest(Files().Where(file => file.Path != missing)))));
            var oversized = Enumerable.Repeat((byte)' ', UpdatePackage.MaxManifestBytes + 1).ToArray();
            await Program.Throws<IntegrationException>(() => Task.FromResult(UpdatePackage.ParseManifest(oversized)));
        });
        add("ZIP verifies per-file hashes even when the outer release digest matches", async () =>
        {
            using var fixture = new Fixture(); var expected = Files();
            var changed = expected.Select(file => file.Path == "SaruCodex.Core.dll"
                ? file with { Content = file.Content.Select(value => (byte)(value ^ 1)).ToArray() } : file);
            await Program.Throws<IntegrationException>(() => fixture.StageAsync(Archive(changed, Manifest(expected))));
            Program.Check(!File.Exists(Path.Combine(fixture.Stage, UpdatePackage.ManifestName)));
            Program.Equal(1, Directory.GetFiles(fixture.Root, "*", SearchOption.TopDirectoryOnly).Length);
        });
        add("ZIP rejects oversized declared expansion before allocating or extracting large files", async () =>
        {
            foreach (bool totalLimit in new[] { false, true })
            {
                using var fixture = new Fixture(); byte[] archive = Archive(Files());
                SetDeclaredLengths(archive, totalLimit ? (uint)UpdatePackage.MaxFileBytes : (uint)UpdatePackage.MaxFileBytes + 1, totalLimit ? 5 : 1);
                await Program.Throws<IntegrationException>(() => fixture.StageAsync(archive));
                Program.Check(!Directory.Exists(fixture.Stage));
            }
        });
        add("ZIP rejects too many entries and a larger-than-allowed manifest before extraction", async () =>
        {
            using (var fixture = new Fixture())
            {
                var entries = Enumerable.Range(0, UpdatePackage.MaxEntries).Select(index => new Entry("extra_" + index + ".dll", [1]));
                await Program.Throws<IntegrationException>(() => fixture.StageAsync(Archive(entries)));
                Program.Check(!Directory.Exists(fixture.Stage));
            }
            using (var fixture = new Fixture())
            {
                await Program.Throws<IntegrationException>(() => fixture.StageAsync(Archive(Files(), new byte[UpdatePackage.MaxManifestBytes + 1])));
                Program.Check(!Directory.Exists(fixture.Stage));
            }
        });
        add("staged ZIP revalidation catches changed payload and changed manifest before installation", async () =>
        {
            foreach (bool changeManifest in new[] { false, true })
            {
                using var fixture = new Fixture(); var staged = await fixture.StageAsync(Archive(Files()));
                if (changeManifest)
                {
                    string path = Path.Combine(staged.Directory, UpdatePackage.ManifestName);
                    var json = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject(); json["Version"] = "0.1.2";
                    await File.WriteAllTextAsync(path, json.ToJsonString());
                }
                else
                {
                    string path = Path.Combine(staged.Directory, "SaruCodex.Core.dll"); var bytes = await File.ReadAllBytesAsync(path); bytes[0] ^= 1;
                    await File.WriteAllBytesAsync(path, bytes);
                }
                await Program.Throws<IntegrationException>(() => { UpdatePackage.VerifyStaged(staged, CancellationToken.None); return Task.CompletedTask; });
            }
        });
        add("ZIP cancellation prevents stage creation and halts staged revalidation", async () =>
        {
            using var fixture = new Fixture(); byte[] archive = Archive(Files()); await File.WriteAllBytesAsync(fixture.Zip, archive);
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            await Program.Throws<OperationCanceledException>(() => UpdatePackage.StageAsync(fixture.Zip, fixture.Stage, Version, Hash(archive), cancelled.Token));
            Program.Check(!Directory.Exists(fixture.Stage));
            var staged = await fixture.StageAsync(archive);
            await Program.Throws<OperationCanceledException>(() => { UpdatePackage.VerifyStaged(staged, cancelled.Token); return Task.CompletedTask; });
        });
    }

    private sealed record Entry(string Path, byte[] Content, int Attributes = 0);
    private static List<Entry> Files() => Required.Select(path => new Entry(path, Encoding.UTF8.GetBytes("synthetic payload " + path))).ToList();
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static byte[] Manifest(IEnumerable<Entry> files) => JsonSerializer.SerializeToUtf8Bytes(new UpdatePackageManifest(1, Version.ToString(),
        files.Select(file => new UpdatePackageFile(file.Path, file.Content.Length, Hash(file.Content))).ToArray()));
    private static byte[] Archive(IEnumerable<Entry> files, byte[]? manifest = null)
    {
        var contents = files.ToArray(); using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in contents.Append(new Entry(UpdatePackage.ManifestName, manifest ?? Manifest(contents))))
            {
                var entry = archive.CreateEntry(file.Path, CompressionLevel.Fastest); entry.ExternalAttributes = file.Attributes;
                using var stream = entry.Open(); stream.Write(file.Content);
            }
        }
        return output.ToArray();
    }
    private static void SetDeclaredLengths(byte[] archive, uint length, int entries)
    {
        int changed = 0;
        for (int offset = 0; offset <= archive.Length - 46 && changed < entries; offset++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(offset, 4)) != 0x02014b50) continue;
            BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(offset + 24, 4), length); changed++;
        }
        Program.Equal(entries, changed);
    }
    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "SaruCodex.PackageTests-" + Guid.NewGuid().ToString("N"));
        public string Zip => Path.Combine(Root, "package.zip");
        public string Stage => Path.Combine(Root, "stage");
        public Fixture() => Directory.CreateDirectory(Root);
        public async Task<StagedUpdate> StageAsync(byte[] archive)
        {
            await File.WriteAllBytesAsync(Zip, archive);
            return await UpdatePackage.StageAsync(Zip, Stage, Version, Hash(archive), CancellationToken.None);
        }
        public void Dispose()
        {
            string root = Path.GetFullPath(Root);
            if (!root.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(root).StartsWith("SaruCodex.PackageTests-", StringComparison.Ordinal)) throw new InvalidOperationException("Unsafe cleanup path");
            Directory.Delete(root, recursive: true);
        }
    }
}
