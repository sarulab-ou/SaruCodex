using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;
using SaruCodex.Core.Updates;

namespace SaruCodex.Updater;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 4 || args[0] != "--apply-plan" || args[2] != "--plan-sha256") return 2;
        UpdatePlan? plan = null;
        string? job = null;
        Mutex? instance = null;
        bool owns = false;
        try
        {
            plan = UpdatePlanFile.Read(args[1], args[3]);
            job = Path.GetDirectoryName(Path.GetFullPath(args[1]))!;
            var staged = new StagedUpdate(plan.StageDirectory, UpdatePackage.ReadManifest(plan.StageDirectory));
            if (staged.Manifest.Version != plan.Version) return 2;
            UpdatePackage.VerifyStaged(staged, CancellationToken.None);
            using var parent = Process.GetProcessById(plan.ParentProcessId);
            if (parent.Id == Environment.ProcessId || parent.StartTime.ToUniversalTime().Ticks != plan.ParentStartTimeUtcTicks) return 2;
            if (!string.Equals(Path.GetFullPath(parent.MainModule?.FileName ?? ""),
                Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(plan.TargetDirectory)), "SaruCodex.exe"), StringComparison.OrdinalIgnoreCase)) return 2;
            // Readiness acknowledges a complete, validated plan. No installation write occurs before normal parent exit.
            File.WriteAllText(Path.Combine(job, "ready.tmp"), args[3]);
            File.Move(Path.Combine(job, "ready.tmp"), Path.Combine(job, "ready"));
            if (!parent.WaitForExit(60000)) return 3;
            string approval = Path.Combine(job, "apply");
            if (!File.Exists(approval) || File.ReadAllText(approval) != args[3]) return 3;

            string mutexName = @"Local\SaruCodex." + (WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName);
            void Acquire()
            {
                instance = new Mutex(false, mutexName);
                try { owns = instance.WaitOne(TimeSpan.FromSeconds(30)); }
                catch (AbandonedMutexException) { owns = true; }
                if (!owns) throw new IOException("SaruCodex is still running.");
            }
            void Release()
            {
                if (owns) instance!.ReleaseMutex();
                owns = false; instance?.Dispose(); instance = null;
            }
            Acquire();
            var result = UpdateInstallation.Apply(staged, plan.TargetDirectory, plan.BackupDirectory, (executable, updated) =>
            {
                Release();
                try
                {
                    string readyId = Guid.NewGuid().ToString("N");
                    using var started = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\SaruCodex.UpdateStarted." + readyId);
                    var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = plan.TargetDirectory };
                    if (!updated) start.ArgumentList.Add("--update-rolled-back");
                    start.ArgumentList.Add("--update-started-event"); start.ArgumentList.Add(readyId);
                    using var process = Process.Start(start) ?? throw new IOException("SaruCodex could not be restarted.");
                    var deadline = Stopwatch.StartNew();
                    while (!started.WaitOne(100))
                    {
                        if (process.HasExited) throw new IOException("SaruCodex exited during startup.");
                        if (deadline.Elapsed >= TimeSpan.FromSeconds(20)) throw new UpdateRestartPendingException();
                    }
                }
                catch (UpdateRestartPendingException) { throw; }
                catch { Acquire(); throw; }
            });
            File.WriteAllBytes(Path.Combine(job, "result.json"), JsonSerializer.SerializeToUtf8Bytes(result));
            return result.Applied ? 0 : result.RecoveryRequired ? 5 : 4;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
        {
            // Do not log paths, process arguments or exception text. Keep the job and backup for recovery.
            if (job is not null)
                try { File.WriteAllText(Path.Combine(job, "failure.txt"), "更新を完了できませんでした。配布ファイルとバックアップは保持されています。"); }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
            if (owns && plan is not null)
            {
                instance!.ReleaseMutex(); owns = false; instance.Dispose(); instance = null;
                try
                {
                    var start = new ProcessStartInfo(Path.Combine(plan.TargetDirectory, "SaruCodex.exe"))
                        { UseShellExecute = false, WorkingDirectory = plan.TargetDirectory };
                    start.ArgumentList.Add("--update-rolled-back");
                    using var process = Process.Start(start);
                }
                catch (Exception failure) when (failure is IOException or System.ComponentModel.Win32Exception or InvalidOperationException) { }
            }
            return 6;
        }
        finally
        {
            if (owns) instance?.ReleaseMutex();
            instance?.Dispose();
        }
    }
}
