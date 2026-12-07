using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SaruCodex.Core;
using SaruCodex.Core.Updates;

namespace SaruCodex.App;

internal static class UpdateLauncher
{
    public static async Task<string> PrepareAsync(string archive, string job, UpdateOffer offer, CancellationToken token)
    {
        var staged = await UpdatePackage.StageAsync(archive, Path.Combine(job, "payload"), offer.Version, offer.Digest, token);
        token.ThrowIfCancellationRequested();
        // The downloaded helper is covered by both the release ZIP hash and its per-file manifest hash.
        // A single-file self-contained copy runs outside the installation, leaving every installed DLL replaceable.
        string helper = Path.Combine(job, "SaruCodex.Updater.exe");
        File.Copy(Path.Combine(staged.Directory, UpdatePackage.HelperRelativePath.Replace('/', Path.DirectorySeparatorChar)), helper, overwrite: false);
        using var current = Process.GetCurrentProcess();
        string planPath = Path.Combine(job, "plan.json");
        string digest = UpdatePlanFile.Write(planPath, new UpdatePlan(1, Path.GetFullPath(AppContext.BaseDirectory), staged.Directory,
            Path.Combine(job, "backup"), current.Id, current.StartTime.ToUniversalTime().Ticks, offer.Version.ToString()));
        var start = new ProcessStartInfo(helper) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = job };
        start.ArgumentList.Add("--apply-plan"); start.ArgumentList.Add(planPath);
        start.ArgumentList.Add("--plan-sha256"); start.ArgumentList.Add(digest);
        using var process = Process.Start(start) ?? throw new IntegrationException("更新用プログラムを起動できませんでした。");
        string ready = Path.Combine(job, "ready");
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!File.Exists(ready))
        {
            token.ThrowIfCancellationRequested();
            if (process.HasExited || DateTime.UtcNow >= deadline)
                throw new IntegrationException("更新準備を確認できませんでした。現在のSaruCodexは終了せず、そのまま利用できます。");
            await Task.Delay(100, token);
        }
        if (await File.ReadAllTextAsync(ready, token) != digest)
            throw new IntegrationException("更新準備の内容が一致しません。更新を確認し直してください。");
        token.ThrowIfCancellationRequested();
        return digest;
    }

    public static void Commit(string job, string digest) => File.WriteAllText(Path.Combine(job, "apply"), digest);
}
