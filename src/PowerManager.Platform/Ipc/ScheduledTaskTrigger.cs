using System.Diagnostics;
using PowerManager.Core.Contracts;

namespace PowerManager.Platform.Ipc;

/// <summary>
/// 异步触发已注册的计划任务（如 Battery-ChargeLimit，不弹出 UAC、无控制台窗口）。
/// 超时后主动终止卡住的 schtasks.exe 子进程，避免残留僵尸进程。
/// </summary>
public static class ScheduledTaskTrigger
{
    public static (bool Started, string? Error) TriggerTask(string taskName = IpcConstants.BatteryChargeTaskName) =>
        TriggerTaskAsync(taskName).GetAwaiter().GetResult();

    public static async Task<(bool Started, string? Error)> TriggerTaskAsync(
        string taskName = IpcConstants.BatteryChargeTaskName,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Process? proc = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Run /TN \"{taskName}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            proc = Process.Start(psi);
            if (proc is null)
            {
                return (false, "无法启动 schtasks.exe。");
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));

            var outputTask = proc.StandardOutput.ReadToEndAsync(deadline.Token);
            var errorTask = proc.StandardError.ReadToEndAsync(deadline.Token);
            await Task.WhenAll(outputTask, errorTask, proc.WaitForExitAsync(deadline.Token)).ConfigureAwait(false);

            if (proc.ExitCode != 0)
            {
                string err = (await errorTask.ConfigureAwait(false)).Trim();
                return (false, string.IsNullOrEmpty(err) ? $"schtasks 退出码 {proc.ExitCode}" : err);
            }

            return (true, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKillProcess(proc);
            return (false, "触发计划任务超时。");
        }
        catch (OperationCanceledException)
        {
            TryKillProcess(proc);
            throw;
        }
        catch (Exception ex)
        {
            TryKillProcess(proc);
            return (false, ex.Message);
        }
        finally
        {
            proc?.Dispose();
        }
    }

    private static void TryKillProcess(Process? proc)
    {
        if (proc is null)
        {
            return;
        }

        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // 进程已退出或权限受限时忽略
        }
    }
}
