using System.Text.Json;

namespace SaruCodex.Core.Updates;

public sealed record UpdateInstallResult(bool Applied, bool RolledBack, bool RecoveryRequired, string Message);

/// <summary>The new process is alive but has not acknowledged startup. Never replace its loaded files.</summary>
public sealed class UpdateRestartPendingException() : Exception("更新後の起動確認が完了していません。");

/// <summary>Synchronous by design: the helper owns a thread-affine named mutex while replacing files.</summary>
public static class UpdateInstallation
{
    public static UpdateInstallResult Apply(StagedUpdate staged, string targetDirectory, string backupDirectory,
        Action<string, bool> restart, CancellationToken token = default, Action<int>? afterFileChanged = null)
    {
        string target = UpdatePaths.DirectoryPath(targetDirectory);
        string stage = UpdatePaths.DirectoryPath(staged.Directory);
        string backup = UpdatePaths.DirectoryPath(backupDirectory);
        string[] roots = [target, stage, backup];
        for (int i = 0; i < roots.Length; i++)
        {
            UpdatePaths.CheckExistingPath(roots[i]);
            for (int j = 0; j < roots.Length; j++)
                if (i != j && (roots[i].Equals(roots[j], StringComparison.OrdinalIgnoreCase)
                    || roots[i].StartsWith(roots[j] + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                    throw UpdatePackage.Fail("更新元・保存先・バックアップ先を別のフォルダーにしてください。");
        }
        if (!File.Exists(UpdatePaths.Child(target, "SaruCodex.exe")) || Directory.Exists(backup) || File.Exists(backup))
            throw UpdatePackage.Fail("更新先またはバックアップ先が不正です。");
        token.ThrowIfCancellationRequested();
        UpdatePackage.VerifyStaged(staged, token);
        string installedManifest = UpdatePaths.Child(target, UpdatePackage.ManifestName);
        var previous = File.Exists(installedManifest) ? UpdatePackage.ReadManifest(target) : null;
        if (previous is not null && Version.Parse(previous.Version) >= Version.Parse(staged.Manifest.Version))
            throw UpdatePackage.Fail("同じか古いバージョンへの差し替えはできません。");
        var incoming = staged.Manifest.Files.Select(f => f.Path).Append(UpdatePackage.ManifestName).ToArray();
        var affected = incoming.Concat(previous?.Files.Select(f => f.Path) ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changed = new List<string>();
        // Back up everything before touching the installation. Unknown files are never enumerated or removed.
        Directory.CreateDirectory(backup);
        foreach (var relative in affected)
        {
            token.ThrowIfCancellationRequested();
            string source = UpdatePaths.Child(target, relative);
            UpdatePaths.CheckExistingPath(source);
            if (Directory.Exists(source)) throw UpdatePackage.Fail("配布ファイルの位置にフォルダーが存在します。");
            if (!File.Exists(source)) continue;
            string destination = UpdatePaths.Child(backup, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination, overwrite: false);
            existing.Add(relative);
        }
        File.WriteAllBytes(Path.Combine(backup, "recovery.json"), JsonSerializer.SerializeToUtf8Bytes(new
        { SchemaVersion = 1, Existing = existing.ToArray(), Affected = affected }));
        try
        {
            int count = 0;
            foreach (var relative in incoming)
            {
                token.ThrowIfCancellationRequested();
                string source = UpdatePaths.Child(stage, relative), destination = UpdatePaths.Child(target, relative);
                UpdatePaths.CheckExistingPath(source); UpdatePaths.CheckExistingPath(destination);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                // Record first, so a failure between replacement and bookkeeping also rolls back.
                changed.Add(relative);
                ReplaceFile(source, destination, relative == UpdatePackage.ManifestName ? null
                    : staged.Manifest.Files.Single(f => f.Path == relative), token);
                afterFileChanged?.Invoke(++count);
            }
            foreach (var relative in affected.Except(incoming, StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                string obsolete = UpdatePaths.Child(target, relative);
                UpdatePaths.CheckExistingPath(obsolete);
                changed.Add(relative);
                File.Delete(obsolete);
                afterFileChanged?.Invoke(++count);
            }
            UpdatePackage.VerifyStaged(new StagedUpdate(target, staged.Manifest), token);
            token.ThrowIfCancellationRequested();
            restart(UpdatePaths.Child(target, "SaruCodex.exe"), true);
            return new(true, false, false, "更新ファイルを差し替え、SaruCodexを再起動しました。");
        }
        catch (UpdateRestartPendingException)
        {
            return new(false, false, true, "更新後のプロセスは動作していますが、画面の起動を確認できません。強制終了や復元は行わず、バックアップを保持しています。");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            bool recovered = true;
            foreach (string relative in changed.Distinct(StringComparer.OrdinalIgnoreCase).Reverse())
            {
                try
                {
                    string destination = UpdatePaths.Child(target, relative);
                    UpdatePaths.CheckExistingPath(destination);
                    if (existing.Contains(relative)) ReplaceFile(UpdatePaths.Child(backup, relative), destination, null, CancellationToken.None);
                    else File.Delete(destination);
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or IntegrationException) { recovered = false; }
            }
            if (!recovered) return new(false, false, true, "更新と復元に失敗しました。更新フォルダーのバックアップを保持しています。");
            try { restart(UpdatePaths.Child(target, "SaruCodex.exe"), false); }
            catch (Exception failure) when (failure is not OutOfMemoryException and not StackOverflowException)
            { return new(false, true, false, "元のファイルへ復元しました。SaruCodexを手動で起動してください。"); }
            return new(false, true, false, "更新できなかったため、元のファイルへ復元して再起動しました。");
        }
    }

    private static void ReplaceFile(string source, string destination, UpdatePackageFile? expected, CancellationToken token)
    {
        UpdatePaths.CheckExistingPath(source); UpdatePaths.CheckExistingPath(destination);
        string temporary = destination + ".sarucodex-update-" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (expected is not null) UpdatePackage.CopyVerified(input, output, expected, token);
                else { token.ThrowIfCancellationRequested(); input.CopyTo(output); }
                output.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

public sealed record UpdatePlan(int SchemaVersion, string TargetDirectory, string StageDirectory, string BackupDirectory,
    int ParentProcessId, long ParentStartTimeUtcTicks, string Version);

public static class UpdatePlanFile
{
    public static string Write(string path, UpdatePlan plan)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(plan);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes); stream.Flush(flushToDisk: true);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
    }

    public static UpdatePlan Read(string path, string digest)
    {
        UpdatePaths.CheckExistingPath(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] bytes = UpdatePackage.ReadBounded(stream, 16384, CancellationToken.None);
        if (!UpdatePackage.DigestMatches(System.Security.Cryptography.SHA256.HashData(bytes), digest))
            throw UpdatePackage.Fail("更新指示のSHA-256が一致しません。");
        var plan = JsonSerializer.Deserialize<UpdatePlan>(bytes, UpdatePackage.JsonOptions);
        if (plan is null || plan.SchemaVersion != 1 || plan.ParentProcessId <= 0 || plan.ParentStartTimeUtcTicks <= 0
            || !Version.TryParse(plan.Version, out var version) || version.Build < 0 || version.Revision >= 0)
            throw UpdatePackage.Fail("更新指示の形式が未対応です。");
        string job = UpdatePaths.DirectoryPath(Path.GetDirectoryName(Path.GetFullPath(path))!);
        if (UpdatePaths.DirectoryPath(plan.StageDirectory) != Path.Combine(job, "payload")
            || UpdatePaths.DirectoryPath(plan.BackupDirectory) != Path.Combine(job, "backup"))
            throw UpdatePackage.Fail("更新ファイルの保存先が不正です。");
        UpdatePaths.CheckExistingPath(plan.TargetDirectory);
        return plan;
    }
}
