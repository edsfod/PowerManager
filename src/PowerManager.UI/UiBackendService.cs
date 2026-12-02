using System.Diagnostics;
using PowerManager.Core.Contracts;
using PowerManager.Core.Logic;
using PowerManager.Core.Models;
using PowerManager.Core.Policy;
using PowerManager.Platform.Ipc;
using PowerManager.Platform.Storage;
using PowerManager.Platform.Win32;

namespace PowerManager.UI;

public sealed class UiBackendService
{
    private readonly AppPaths _paths;
    private readonly string _pipeName;
    private readonly bool _dryRun;
    private readonly RotatingUtcLogger _errorLog;
    private readonly Func<string, CancellationToken, Task<(bool Started, string? Error)>> _triggerTaskAsync;
    private readonly TimeSpan _ecWaitTimeout;
    private readonly int _connectTimeoutMs;
    private readonly int _responseTimeoutMs;
    private int _statusFailure;

    public UiBackendService(AppPaths paths, string pipeName, bool dryRun)
        : this(paths, pipeName, dryRun, triggerTaskAsync: null, ecWaitTimeout: null, connectTimeoutMs: null, responseTimeoutMs: null)
    {
    }

    internal UiBackendService(
        AppPaths paths,
        string pipeName,
        bool dryRun,
        Func<string, CancellationToken, Task<(bool Started, string? Error)>>? triggerTaskAsync,
        TimeSpan? ecWaitTimeout = null,
        int? connectTimeoutMs = null,
        int? responseTimeoutMs = null)
    {
        _paths = paths;
        _pipeName = pipeName;
        _dryRun = dryRun;
        _errorLog = new RotatingUtcLogger(paths.UiErrorLogPath);
        _triggerTaskAsync = triggerTaskAsync ?? ScheduledTaskTrigger.TriggerTaskAsync;
        _ecWaitTimeout = ecWaitTimeout ?? TimeSpan.FromSeconds(6.5);
        _connectTimeoutMs = connectTimeoutMs ?? 2000;
        _responseTimeoutMs = responseTimeoutMs ?? 5000;
    }

    public static string TranslateRevertReason(string? text) => UiStateFormatter.TranslateRevertReason(text);

    public bool GetRulesExpandedPref() => LoadPrefs().RulesExpanded;

    public void SaveRulesExpandedPref(bool expanded)
    {
        var prefs = LoadPrefs();
        if (prefs.RulesExpanded != expanded)
        {
            SavePrefs(prefs with { RulesExpanded = expanded });
        }
    }

    public async Task<UiStateView> GetStateAsync(CancellationToken ct = default)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var prefs = LoadPrefs();

        var liveWinTask = Task.Run(WindowsBatteryWmiReader.TryRead, ct);

        bool agentOnline = false;
        bool agentBusy = false;
        bool forcedSleep = false;
        ModeState? modeState = null;
        try
        {
            var resp = await AgentNamedPipeClient.SendAsync(
                new AgentIpcRequest(AgentIpcCommand.GetStatus),
                _pipeName,
                timeoutMs: _connectTimeoutMs,
                ct: ct,
                responseTimeoutMs: _responseTimeoutMs).ConfigureAwait(false);
            if (resp.Ok)
            {
                agentOnline = true;
                forcedSleep = resp.ForcedSleepActive;
                modeState = resp.ModeState;
                if (Interlocked.Exchange(ref _statusFailure, 0) != 0)
                {
                    _errorLog.TryWrite("INFO", $"GetStatus recovered (pipe={_pipeName}).");
                }
            }
            else
            {
                LogStatusFailure(1, resp.Message ?? "Unknown error");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            agentBusy = ex is AgentResponseTimeoutException;
            LogStatusFailure(agentBusy ? 2 : 1, $"{ex.GetType().Name}: {ex.Message}");
        }

        modeState ??= ReadJsonSafe<ModeState>(_paths.ModeJsonPath) ?? ModeState.CreateNormal(nowUtc);

        WindowsBatteryTelemetry? liveWin = null;
        try
        {
            liveWin = await liveWinTask.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 非提权 BatteryStatus 读取失败或超时时自动降级回 state.json 缓存
        }

        var (osAc, osPct) = PowerSchemeInterop.GetOsPowerStatus();
        var state = ReadJsonSafe<ChargeStateSnapshot>(_paths.StateJsonPath);
        bool acOnline = osAc ?? liveWin?.Online ?? state?.OsPower.AcOnline ?? false;
        int? pct = osPct ?? state?.OsPower.Percent;

        var powerModeView = new UiPowerModeView(
            Ac: UiStateFormatter.FormatPowerModeZh(PowerSchemeInterop.GetUserPowerMode(ac: true)),
            Dc: UiStateFormatter.FormatPowerModeZh(PowerSchemeInterop.GetUserPowerMode(ac: false)));

        return new UiStateView(
            Agent: agentOnline,
            DryRun: _dryRun,
            ForcedSleep: forcedSleep,
            RulesExpanded: prefs.RulesExpanded,
            DataDir: _paths.DataDir,
            Mode: UiStateFormatter.BuildModeView(modeState, prefs.Hours, nowUtc),
            PowerMode: powerModeView,
            Battery: UiStateFormatter.BuildBatteryView(acOnline, pct, state, nowUtc, liveWin),
            Boost: UiStateFormatter.BuildBoostView(state?.Boost, nowUtc),
            BoostPrefs: UiStateFormatter.BuildBoostPrefsView(prefs),
            AgentBusy: agentBusy);
    }

    public async Task<UiActionResult> SetModeAsync(string mode, int? hours, CancellationToken ct = default)
    {
        bool isRun = string.Equals(mode, "run", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mode, ModeState.ModeKeepRunningValue, StringComparison.OrdinalIgnoreCase);

        int resolvedHours = hours.HasValue && PowerModeCalculator.IsValidKeepRunningDuration(hours.Value)
            ? hours.Value
            : PowerPolicy.KeepRunningDefaultHours;

        if (isRun)
        {
            SavePrefs(LoadPrefs() with { Hours = resolvedHours });
        }

        var req = isRun
            ? new AgentIpcRequest(AgentIpcCommand.SetMode, AgentMode.KeepRunning, resolvedHours)
            : new AgentIpcRequest(AgentIpcCommand.SetMode, AgentMode.Normal);

        async Task<AgentIpcResponse> SendModeAsync() => await AgentNamedPipeClient.SendAsync(
            req, _pipeName, timeoutMs: _connectTimeoutMs, ct: ct, responseTimeoutMs: Math.Max(_responseTimeoutMs, 1000)).ConfigureAwait(false);

        try
        {
            AgentIpcResponse resp;
            try
            {
                resp = await SendModeAsync().ConfigureAwait(false);
            }
            catch (TimeoutException ex) when (ex is not AgentResponseTimeoutException && !_dryRun)
            {
                _errorLog.TryWrite("WARN", $"SetMode {req.Mode}: initial connection timed out; requesting Agent startup.");
                var startup = await StartAgentAsync(ct).ConfigureAwait(false);
                if (!startup.Ok)
                {
                    return startup;
                }
                resp = await SendModeAsync().ConfigureAwait(false);
            }

            return resp.Ok
                ? new UiActionResult(true)
                : new UiActionResult(false, resp.Message ?? "切换模式失败。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _errorLog.TryWrite("WARN", $"SetMode {req.Mode} (pipe={_pipeName}): {ex}");
            return new UiActionResult(false, ex is TimeoutException and not AgentResponseTimeoutException
                ? "无法连接常驻程序，请检查右上角状态或查看 ui\\error.log。"
                : "切换请求未收到有效确认，请刷新并核对当前模式。");
        }
    }

    private void LogStatusFailure(int failure, string message)
    {
        if (Interlocked.Exchange(ref _statusFailure, failure) != failure)
        {
            _errorLog.TryWrite("WARN", $"GetStatus (pipe={_pipeName}): {message}");
        }
    }

    public Task<UiActionResult> RequestBoostAsync(int target, int holdMinutes, double maxHours, CancellationToken ct = default)
    {
        var boostReq = new BoostRequest(target, holdMinutes, maxHours);
        if (!boostReq.TryValidate(out string? err))
        {
            return Task.FromResult(new UiActionResult(false, err ?? "冲高参数超出允许范围。"));
        }

        SavePrefs(LoadPrefs() with
        {
            BoostTarget = target,
            BoostHold = holdMinutes,
            BoostMaxHours = maxHours
        });

        var ecReq = new EcTaskRequest(
            Kind: EcTaskRequestKind.Boost,
            Reason: "ui-boost",
            Boost: boostReq,
            CreatedAtUtc: DateTimeOffset.UtcNow);

        return SubmitEcTaskRequestAsync(
            ecReq,
            writeErrPrefix: "写入冲高请求失败",
            dryRunPrefix: "[dry-run] 已写入冲高请求文件",
            taskErrSuffix: "：请以管理员身份运行一次 install.ps1，或查看 battery-charge\\error.log。",
            successMsg: null,
            ct);
    }

    /// <summary>
    /// 在冲高进行中手动提前结束冲高，并立即回落至日常 75%–80% 充电阈值。
    /// </summary>
    public Task<UiActionResult> CancelBoostAsync(CancellationToken ct = default)
    {
        var ecReq = new EcTaskRequest(
            Kind: EcTaskRequestKind.CancelBoost,
            Reason: "ui-cancel-boost",
            Boost: null,
            CreatedAtUtc: DateTimeOffset.UtcNow);

        return SubmitEcTaskRequestAsync(
            ecReq,
            writeErrPrefix: "写入取消冲高请求失败",
            dryRunPrefix: "[dry-run] 已写入取消冲高请求",
            taskErrSuffix: "：请以管理员身份运行一次 install.ps1，或查看 battery-charge\\error.log。",
            successMsg: $"已结束冲高，充电区间回到 {PowerPolicy.DefaultChargeStartPercent}%–{PowerPolicy.DefaultChargeStopPercent}%",
            ct);
    }

    /// <summary>
    /// 按需触发一次 Battery-ChargeLimit 刷新 EC 温度/功耗/阈值读数（零轮询，无 UAC）。
    /// </summary>
    public Task<UiActionResult> RefreshEcAsync(CancellationToken ct = default)
    {
        var ecReq = new EcTaskRequest(
            Kind: EcTaskRequestKind.Trigger,
            Reason: "ui-refresh",
            Boost: null,
            CreatedAtUtc: DateTimeOffset.UtcNow);

        return SubmitEcTaskRequestAsync(
            ecReq,
            writeErrPrefix: "写入刷新请求失败",
            dryRunPrefix: "[dry-run] 已写入刷新请求",
            taskErrSuffix: "。",
            successMsg: "已刷新 EC 读数",
            ct);
    }

    /// <summary>
    /// 打开界面时后台静默触发一次非阻塞 EC 刷新（不卡首屏；10 秒内刚刷新过或 dry-run 时跳过）。
    /// 完成后由 MainForm 的 state.json FileSystemWatcher 自动推送前端刷新。
    /// </summary>
    public async Task TriggerBackgroundEcRefreshOnOpenAsync(CancellationToken ct = default)
    {
        if (_dryRun)
        {
            return;
        }

        var nowUtc = DateTimeOffset.UtcNow;
        var prev = ReadJsonSafe<ChargeStateSnapshot>(_paths.StateJsonPath);
        if (prev is not null && nowUtc >= prev.UpdatedAtUtc && (nowUtc - prev.UpdatedAtUtc) < TimeSpan.FromSeconds(10))
        {
            return;
        }

        try
        {
            _paths.EnsureDirectoriesExist();
            var ecReq = new EcTaskRequest(
                Kind: EcTaskRequestKind.Trigger,
                Reason: "ui-open",
                Boost: null,
                CreatedAtUtc: nowUtc);
            AtomicFileStore.WriteEcRequestAtomic(_paths, ecReq);

            var (started, err) = await _triggerTaskAsync(IpcConstants.BatteryChargeTaskName, ct)
                .ConfigureAwait(false);
            if (!started)
            {
                _errorLog.TryWrite("WARN", $"Background ui-open EC refresh trigger failed: {err}");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _errorLog.TryWrite("WARN", $"Background ui-open EC refresh failed: {ex.Message}");
        }
    }

    public UiActionResult OpenDataDir()
    {
        try
        {
            _paths.EnsureDirectoriesExist();
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{_paths.DataDir}\"",
                UseShellExecute = true
            });
            return new UiActionResult(true);
        }
        catch (Exception ex)
        {
            return new UiActionResult(false, $"无法打开数据目录：{ex.Message}");
        }
    }

    public async Task<UiActionResult> StartAgentAsync(CancellationToken ct = default)
    {
        if (_dryRun)
        {
            return new UiActionResult(false, "[dry-run] 已跳过触发生产计划任务 PowerManager-Agent。");
        }

        var (started, err) = await _triggerTaskAsync(IpcConstants.AgentTaskName, ct)
            .ConfigureAwait(false);
        if (!started)
        {
            _errorLog.TryWrite("WARN", $"StartAgent: scheduled task trigger failed: {err}");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(started ? 10 : 3));
        try
        {
            while (true)
            {
                try
                {
                    var ping = await AgentNamedPipeClient.SendAsync(
                        new AgentIpcRequest(AgentIpcCommand.Ping),
                        _pipeName,
                        timeoutMs: 1000,
                        ct: deadline.Token,
                        responseTimeoutMs: 3000).ConfigureAwait(false);
                    if (ping.Ok)
                    {
                        return new UiActionResult(true);
                    }
                }
                catch (Exception ex) when (ex is TimeoutException or IOException)
                {
                    // 等待常驻启动或处理完当前事件
                }

                await Task.Delay(150, deadline.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            _errorLog.TryWrite("WARN", $"StartAgent: no Ping response (pipe={_pipeName}, taskTriggered={started}).");
        }

        return new UiActionResult(false, started
            ? "已请求启动，常驻尚未响应。可刷新状态或查看诊断日志。"
            : $"没能启动常驻程序（{err ?? "未知错误"}）：请以管理员身份运行一次 install.ps1。");
    }

    private async Task<UiActionResult> SubmitEcTaskRequestAsync(
        EcTaskRequest ecReq,
        string writeErrPrefix,
        string dryRunPrefix,
        string taskErrSuffix,
        string? successMsg,
        CancellationToken ct)
    {
        DateTimeOffset? prevStateUpdatedUtc = ReadJsonSafe<ChargeStateSnapshot>(_paths.StateJsonPath)?.UpdatedAtUtc;
        DateTime? prevStateWriteUtc = File.Exists(_paths.StateJsonPath)
            ? File.GetLastWriteTimeUtc(_paths.StateJsonPath)
            : null;

        string reqPath;
        try
        {
            _paths.EnsureDirectoriesExist();
            reqPath = AtomicFileStore.WriteEcRequestAtomic(_paths, ecReq);
        }
        catch (Exception ex)
        {
            return new UiActionResult(false, $"{writeErrPrefix}：{ex.Message}");
        }

        if (_dryRun)
        {
            return new UiActionResult(true, $"{dryRunPrefix}：{Path.GetFileName(reqPath)}");
        }

        var (started, triggerErr) = await _triggerTaskAsync(IpcConstants.BatteryChargeTaskName, ct)
            .ConfigureAwait(false);
        if (!started)
        {
            return new UiActionResult(
                false,
                $"计划任务 {IpcConstants.BatteryChargeTaskName} 没有响应（{triggerErr ?? "未知错误"}）{taskErrSuffix}");
        }

        bool stateUpdated = await AtomicFileStore.WaitForEcStateRefreshAsync(
            reqPath,
            _paths.StateJsonPath,
            prevStateUpdatedUtc,
            prevStateWriteUtc,
            _ecWaitTimeout,
            ct).ConfigureAwait(false);
        if (!stateUpdated)
        {
            _errorLog.TryWrite("WARN", $"EC task {ecReq.Kind} ({ecReq.Reason}) did not update state.json within {_ecWaitTimeout.TotalSeconds:0.#}s.");
            return new UiActionResult(
                false,
                "已触发硬件任务，但 6.5 秒内未收到新读数，请稍后按 F5 刷新或查看 battery-charge\\error.log。");
        }

        return new UiActionResult(true, successMsg);
    }

    private UiPrefs LoadPrefs() => ReadJsonSafe<UiPrefs>(_paths.PrefsJsonPath) ?? new UiPrefs();

    private void SavePrefs(UiPrefs prefs)
    {
        try
        {
            _paths.EnsureDirectoriesExist();
            AtomicFileStore.WriteJsonAtomic(_paths.PrefsJsonPath, prefs);
        }
        catch
        {
            // 偏好写入失败不阻断核心控制流程
        }
    }

    private static T? ReadJsonSafe<T>(string path)
    {
        try
        {
            return AtomicFileStore.ReadJsonOrDefault<T>(path);
        }
        catch
        {
            return default;
        }
    }
}
