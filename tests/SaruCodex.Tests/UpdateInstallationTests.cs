using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SaruCodex.Core;
using SaruCodex.Core.Updates;

namespace SaruCodex.Tests;

internal static class UpdateInstallationTests
{
    public static void Register(Action<string, Func<Task>> add)
    {
        add("installation replaces declared app files while preserving settings and unrelated files", () =>
        {
            using var fixture = new Fixture(); var old = Snapshot(fixture.Target);
            var launches = new List<(string Path, bool Updated)>();
            var result = UpdateInstallation.Apply(fixture.Staged, fixture.Target, fixture.Backup, (path, updated) => launches.Add((path, updated)));
            Program.Check(result.Applied && !result.RolledBack && !result.RecoveryRequired);
            Program.Equal(1, launches.Count); Program.Equal((Path.Combine(fixture.Target, "SaruCodex.exe"), true), launches.Single());
            UpdatePackage.VerifyStaged(new StagedUpdate(fixture.Target, fixture.Staged.Manifest), CancellationToken.None);
            Program.Check(!File.Exists(Path.Combine(fixture.Target, "obsolete.dll")));
            Program.Check(File.Exists(Path.Combine(fixture.Target, "added.dll")));
            foreach (string name in new[] { "settings.json", "unrelated.dll", "notes.txt" })
                Program.Check(old[name].SequenceEqual(File.ReadAllBytes(Path.Combine(fixture.Target, name))));
            Program.Equal("private fixture preferences", File.ReadAllText(fixture.UserSettings));
            Program.Check(old["SaruCodex.exe"].SequenceEqual(File.ReadAllBytes(Path.Combine(fixture.Backup, "SaruCodex.exe"))));
            Program.Check(File.Exists(Path.Combine(fixture.Backup, "recovery.json")));
            return Task.CompletedTask;
        });
        add("installation without an old manifest preserves files whose ownership is unknown", () =>
        {
            using var fixture = new Fixture(); File.Delete(Path.Combine(fixture.Target, UpdatePackage.ManifestName));
            var obsolete = File.ReadAllBytes(Path.Combine(fixture.Target, "obsolete.dll"));
            var result = UpdateInstallation.Apply(fixture.Staged, fixture.Target, fixture.Backup, (_, _) => { });
            Program.Check(result.Applied); Program.Check(obsolete.SequenceEqual(File.ReadAllBytes(Path.Combine(fixture.Target, "obsolete.dll"))));
            Program.Equal("private fixture preferences", File.ReadAllText(fixture.UserSettings));
            return Task.CompletedTask;
        });
        add("installation failures restore replaced deleted and newly added files plus the old manifest", () =>
        {
            foreach (string phase in new[] { "early", "manifest", "obsolete" })
            {
                using var fixture = new Fixture(); var before = Snapshot(fixture.Target); var launches = new List<bool>();
                int failAfter = phase == "early" ? 2 : fixture.Staged.Manifest.Files.Count + (phase == "manifest" ? 1 : 2);
                var result = UpdateInstallation.Apply(fixture.Staged, fixture.Target, fixture.Backup, (_, updated) => launches.Add(updated),
                    afterFileChanged: count => { if (count == failAfter) throw new IOException("synthetic disk failure"); });
                Program.Check(!result.Applied && result.RolledBack && !result.RecoveryRequired);
                Same(before, Snapshot(fixture.Target)); Program.Check(launches.SequenceEqual([false]));
                Program.Equal("private fixture preferences", File.ReadAllText(fixture.UserSettings));
                Program.Check(File.Exists(Path.Combine(fixture.Backup, "recovery.json")));
            }
            return Task.CompletedTask;
        });
        add("installation cancellation before changes leaves the app and backup untouched", async () =>
        {
            using var fixture = new Fixture(); var before = Snapshot(fixture.Target); using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            await Program.Throws<OperationCanceledException>(() => Task.FromResult(UpdateInstallation.Apply(fixture.Staged, fixture.Target, fixture.Backup,
                (_, _) => throw new InvalidOperationException("must not restart"), cancelled.Token)));
            Same(before, Snapshot(fixture.Target)); Program.Check(!Directory.Exists(fixture.Backup));
        });
        add("installation cancellation during replacement rolls back before restarting the old version", () =>
        {
            using var fixture = new Fixture(); var before = Snapshot(fixture.Target); using var cancelled = new CancellationTokenSource(); var launches = new List<bool>();
            var result = UpdateInstallation.Apply(fixture.Staged, fixture.Target, fixture.Backup, (_, updated) => launches.Add(updated), cancelled.Token,
                count => { if (count == 2) cancelled.Cancel(); });
            Program.Check(result.RolledBack && !result.Applied && !result.RecoveryRequired);
            Same(before, Snapshot(fixture.Target)); Program.Check(launches.SequenceEqual([false]));
            return Task.CompletedTask;
        });
        add("a failed new-version restart restores files before attempting the old version", () =>
        {
            using var fixture = new Fixture(); var before = Snapshot(fixture.Target); var launches = new List<bool>();
            var result = UpdateInstallation.Apply(fixture.Staged, fixture.Target, fixture.Backup, (_, updated) =>
            {
                launches.Add(updated);
                if (updated) throw new IOException("synthetic launch failure");
                Same(before, Snapshot(fixture.Target));
            });
            Program.Check(result.RolledBack && !result.Applied && !result.RecoveryRequired);
            Program.Check(launches.SequenceEqual([true, false])); Same(before, Snapshot(fixture.Target));
            return Task.CompletedTask;
        });
        add("a failed old-version restart still reports restored files and preserves recovery data", () =>
        {
            using var fixture = new Fixture(); var before = Snapshot(fixture.Target);
            var result = UpdateInstallation.Apply(fixture.Staged, fixture.Target, fixture.Backup, (_, _) => throw new IOException("synthetic launch failure"));
            Program.Check(result.RolledBack && !result.Applied && !result.RecoveryRequired);
            Same(before, Snapshot(fixture.Target)); Program.Check(File.Exists(Path.Combine(fixture.Backup, "recovery.json")));
            Program.Check(result.Message.Contains("手動", StringComparison.Ordinal));
            return Task.CompletedTask;
        });
        add("an alive but unacknowledged new process never triggers rollback of its loaded files", () =>
        {
            using var fixture = new Fixture(); var before = Snapshot(fixture.Target); Dictionary<string, byte[]>? atRestart = null;
            var launches = new List<bool>();
            var result = UpdateInstallation.Apply(fixture.Staged, fixture.Target, fixture.Backup, (_, updated) =>
            {
                launches.Add(updated); atRestart = Snapshot(fixture.Target);
                throw new UpdateRestartPendingException();
            });
            Program.Check(!result.Applied && !result.RolledBack && result.RecoveryRequired);
            Program.Check(launches.SequenceEqual([true])); Same(atRestart!, Snapshot(fixture.Target));
            UpdatePackage.VerifyStaged(new StagedUpdate(fixture.Target, fixture.Staged.Manifest), CancellationToken.None);
            Program.Check(before["SaruCodex.exe"].SequenceEqual(File.ReadAllBytes(Path.Combine(fixture.Backup, "SaruCodex.exe"))));
            Program.Equal("private fixture preferences", File.ReadAllText(fixture.UserSettings));
            return Task.CompletedTask;
        });
        add("rollback failure retains backup and does not restart a partially recovered installation", () =>
        {
            using var fixture = new Fixture(); var launches = new List<bool>(); FileStream? locked = null;
            try
            {
                var result = UpdateInstallation.Apply(fixture.Staged, fixture.Target, fixture.Backup, (_, updated) => launches.Add(updated),
                    afterFileChanged: count =>
                    {
                        if (count != 1) return;
                        locked = new FileStream(Path.Combine(fixture.Target, "SaruCodex.exe"), FileMode.Open, FileAccess.Read, FileShare.Read);
                        throw new IOException("synthetic locked destination");
                    });
                Program.Check(!result.Applied && !result.RolledBack && result.RecoveryRequired); Program.Equal(0, launches.Count);
                Program.Check(File.Exists(Path.Combine(fixture.Backup, "SaruCodex.exe")));
                Program.Check(File.Exists(Path.Combine(fixture.Backup, "recovery.json")));
            }
            finally { locked?.Dispose(); }
            return Task.CompletedTask;
        });
        add("installation preflight rejects changed staging same-version and overlapping roots without app writes", async () =>
        {
            foreach (string fault in new[] { "staging", "version", "overlap", "backup", "missing-app" })
            {
                using var fixture = new Fixture(); string backup = fixture.Backup;
                switch (fault)
                {
                    case "staging": File.WriteAllText(Path.Combine(fixture.Stage, "SaruCodex.dll"), "modified"); break;
                    case "version":
                        var manifest = UpdatePackage.ReadManifest(fixture.Target) with { Version = fixture.Staged.Manifest.Version };
                        File.WriteAllBytes(Path.Combine(fixture.Target, UpdatePackage.ManifestName), JsonSerializer.SerializeToUtf8Bytes(manifest)); break;
                    case "overlap": backup = Path.Combine(fixture.Target, "backup"); break;
                    case "backup": Directory.CreateDirectory(backup); File.WriteAllText(Path.Combine(backup, "preserve.txt"), "existing backup"); break;
                    case "missing-app": File.Delete(Path.Combine(fixture.Target, "SaruCodex.exe")); break;
                }
                var before = Snapshot(fixture.Target);
                await Program.Throws<IntegrationException>(() => Task.FromResult(UpdateInstallation.Apply(fixture.Staged, fixture.Target, backup,
                    (_, _) => throw new InvalidOperationException("must not restart"))));
                Same(before, Snapshot(fixture.Target));
                if (fault == "backup") Program.Equal("existing backup", File.ReadAllText(Path.Combine(backup, "preserve.txt")));
                else Program.Check(!Directory.Exists(backup));
            }
        });
        add("update plans bind their hash and staging paths and cannot overwrite an existing plan", async () =>
        {
            using var fixture = new Fixture(); string path = Path.Combine(fixture.Root, "update-plan.json"); var plan = fixture.Plan;
            string digest = UpdatePlanFile.Write(path, plan); Program.Equal(plan, UpdatePlanFile.Read(path, digest));
            await Program.Throws<IOException>(() => Task.FromResult(UpdatePlanFile.Write(path, plan)));
            await Program.Throws<IntegrationException>(() => Task.FromResult(UpdatePlanFile.Read(path, new string('0', 64))));
            await File.AppendAllTextAsync(path, " ");
            await Program.Throws<IntegrationException>(() => Task.FromResult(UpdatePlanFile.Read(path, digest)));
        });
        add("update plans reject outside staging invalid process identities and unsupported schemas", async () =>
        {
            foreach (var mutate in new Func<UpdatePlan, UpdatePlan>[] {
                plan => plan with { StageDirectory = Path.Combine(Path.GetDirectoryName(plan.StageDirectory)!, "foreign") },
                plan => plan with { BackupDirectory = plan.TargetDirectory }, plan => plan with { ParentProcessId = 0 },
                plan => plan with { ParentStartTimeUtcTicks = 0 }, plan => plan with { SchemaVersion = 2 }, plan => plan with { Version = "0.1" }
            })
            {
                using var fixture = new Fixture(); string path = Path.Combine(fixture.Root, "update-plan.json");
                string digest = UpdatePlanFile.Write(path, mutate(fixture.Plan));
                await Program.Throws<IntegrationException>(() => Task.FromResult(UpdatePlanFile.Read(path, digest)));
            }
        });
    }

    private static Dictionary<string, byte[]> Snapshot(string root) => Directory.GetFiles(root, "*", SearchOption.AllDirectories)
        .ToDictionary(path => Path.GetRelativePath(root, path), File.ReadAllBytes, StringComparer.OrdinalIgnoreCase);
    private static void Same(Dictionary<string, byte[]> expected, Dictionary<string, byte[]> actual)
    {
        Program.Check(expected.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(actual.Keys));
        foreach (var (path, content) in expected) Program.Check(content.SequenceEqual(actual[path]));
    }
    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "SaruCodex.InstallationTests-" + Guid.NewGuid().ToString("N"));
        public string Target => Path.Combine(Root, "target");
        public string Stage => Path.Combine(Root, "payload");
        public string Backup => Path.Combine(Root, "backup");
        public string UserSettings => Path.Combine(Root, "user-data", "settings.json");
        public StagedUpdate Staged { get; }
        public UpdatePlan Plan => new(1, Target, Stage, Backup, 12345, 1000000, Staged.Manifest.Version);
        public Fixture()
        {
            Directory.CreateDirectory(Root);
            WriteDistribution(Target, "0.1.0", "old", "obsolete.dll");
            Staged = new(Stage, WriteDistribution(Stage, "0.1.1", "new", "added.dll"));
            foreach (string path in new[] { "settings.json", "unrelated.dll", "notes.txt" }) File.WriteAllText(Path.Combine(Target, path), "preserved " + path);
            Directory.CreateDirectory(Path.GetDirectoryName(UserSettings)!); File.WriteAllText(UserSettings, "private fixture preferences");
        }
        private static UpdatePackageManifest WriteDistribution(string directory, string version, string label, string extra)
        {
            string[] paths = ["SaruCodex.exe", "SaruCodex.dll", "SaruCodex.Core.dll", "SaruCodex.deps.json", "SaruCodex.runtimeconfig.json",
                "hostfxr.dll", "hostpolicy.dll", "coreclr.dll", "updater/SaruCodex.Updater.exe", extra];
            var files = new List<UpdatePackageFile>();
            foreach (string relative in paths)
            {
                string destination = Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                byte[] contents = Encoding.UTF8.GetBytes(label + " synthetic " + relative); File.WriteAllBytes(destination, contents);
                files.Add(new(relative, contents.Length, Convert.ToHexString(SHA256.HashData(contents))));
            }
            var manifest = new UpdatePackageManifest(1, version, files);
            File.WriteAllBytes(Path.Combine(directory, UpdatePackage.ManifestName), JsonSerializer.SerializeToUtf8Bytes(manifest));
            return manifest;
        }
        public void Dispose()
        {
            string root = Path.GetFullPath(Root);
            if (!root.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(root).StartsWith("SaruCodex.InstallationTests-", StringComparison.Ordinal)) throw new InvalidOperationException("Unsafe cleanup path");
            Directory.Delete(root, recursive: true);
        }
    }
}
