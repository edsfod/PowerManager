using System.Diagnostics;
using PowerManager.Core.Contracts;
using PowerManager.Core.Logic;
using PowerManager.Core.Models;
using PowerManager.Core.Policy;
using PowerManager.Platform.Ipc;
using PowerManager.Platform.Storage;
using PowerManager.Platform.Win32;

namespace PowerManager.Agent;

/// <summary>
/// 纯事件驱动常驻调度核心（单一 Waitable Timer + Win32 消息循环 + Named Pipe 控制）。
/// 所有状态转移均在主消息循环单线程执行，避免并发状态竞争。
/// </summary>
public sealed class AgentController : IDisposable
{
    private sealed record PendingIpcItem(AgentIpcRequest Request, TaskCompletionSource<AgentIpcResponse> Completion);

    private readonly AppPaths _paths;
    private readonly string _pipeName;
    private readonly bool _dryRun;
    private readonly RotatingUtcLogger _log;
    private readonly RotatingUtcLogger _errorLog;
    private readonly LinkedList<PendingIpcItem> _ipcQueue = new();
    private readonly AutoResetEvent _ipcSignal = new(false);
    private readonly CancellationTokenSource _cts = new();

    private readonly WaitableTimerHandle _timer = new();
    private readonly AgentMessageWindow _window = new();
    private readonly AgentNamedPipeServer _pipeServer;
    private readonly IAgentSystemActions _actions;
    private readonly IAgentEnvironment _env;
    private readonly AgentAlarmScheduler _scheduler;
    private readonly WakeSummaryCoordinator _wakeSummary;
    private readonly FileSystemWatcher _stateWatcher;
    private int _stateFileDirty;

    private ModeState _modeState;
    private bool _acOnline;
    private int _batteryPercent;
    private bool _lidClosed;
    private bool _displayOn = true;

    private ForcedSleepState? _forcedSleep;
    private DateTimeOffset? _normalLidSleepDueUtc;
    private DateTimeOffset? _commuteTempCheckDueUtc;
    private DateTimeOffset? _commuteTempReadDueUtc;
    private DateTimeOffset? _boostRevertCooldownUntilUtc;
    private DateTimeOffset? _boostTargetTriggerCooldownUntilUtc;

    public AgentController(AppPaths paths, string pipeName, bool dryRun)
        : this(paths, pipeName, dryRun, actions: null, environment: null)
    {
    }

    internal AgentController(
        AppPaths paths,
        string pipeName,
        bool dryRun,
        IAgentSystemActions? actions,
        IAgentEnvironment? environment)
    {
        _paths = paths;
        _pipeName = pipeName;
        _dryRun = dryRun;
        _env = environment ?? DefaultAgentEnvironment.Instance;
        _log = new RotatingUtcLogger(paths.AgentLogPath);
        _errorLog = new RotatingUtcLogger(paths.AgentErrorLogPath);

        _paths.EnsureDirectoriesExist();
        _modeState = AtomicFileStore.ReadJsonOrDefault<ModeState>(_paths.ModeJsonPath)
            ?? ModeState.CreateNormal(_env.UtcNow);

        var (ac, pct) = _env.GetOsPowerStatus();
        _acOnline = ac ?? true;
        _batteryPercent = pct ?? 100;

        _actions = actions ?? new AgentSystemActions(_paths, _dryRun, _log, _errorLog);
        _scheduler = new AgentAlarmScheduler(_paths, _timer);
        _wakeSummary = new WakeSummaryCoordinator(
            _log,
            _errorLog,
            _actions.SendToastSafe,
            _cts.Token,
            initialSessionLocked: _env.IsSessionLocked());
        _pipeServer = new AgentNamedPipeServer(EnqueueIpcAsync, _pipeName, message => _errorLog.TryWrite("WARN", message));
        _window.SystemEventReceived += OnSystemEvent;

        // 纯事件驱动监听 state.json 变更（UI 发起冲高、到达目标电量写入 FullSinceUtc 或回落完成后立即重算单一 Waitable Timer）
        _stateWatcher = new FileSystemWatcher(_paths.BatteryChargeDir, "state.json")
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime
        };
        _stateWatcher.Changed += OnStateFileChanged;
        _stateWatcher.Created += OnStateFileChanged;
        _stateWatcher.Renamed += OnStateFileChanged;
        _stateWatcher.EnableRaisingEvents = true;
    }

    private void OnStateFileChanged(object sender, FileSystemEventArgs e)
    {
        Interlocked.Exchange(ref _stateFileDirty, 1);
        try
        {
            _ipcSignal.Set();
        }
        catch (ObjectDisposedException)
        {
            // 关闭阶段忽略
        }
    }

    public void Run()
    {
        ToastNotifierHelper.SetProcessAppUserModelId();
        _log.TryWrite("INFO", $"Agent starting (pid={Environment.ProcessId}, dryRun={_dryRun}, dataDir=\"{_paths.DataDir}\", pipe=\"{_pipeName}\")");
        using (var process = Process.GetCurrentProcess())
        {
            try
            {
                if (process.PriorityClass != ProcessPriorityClass.AboveNormal)
                {
                    process.PriorityClass = ProcessPriorityClass.AboveNormal;
                }
                _log.TryWrite("INFO", $"Agent process priority: {process.PriorityClass}");
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                _errorLog.TryWrite("WARN", $"Could not set AboveNormal process priority: {ex.Message}");
            }
        }

        _actions.EnsureOriginalSnapshot();
        EvaluateModeExpiryIfNeeded(_env.UtcNow);
        _actions.ApplyPowerScheme(_modeState.ParsedMode, _forcedSleep is not null, "startup");
        _actions.ApplyWindowsPowerMode(_acOnline, _batteryPercent, "startup");
        ScheduleCommuteCheckIfNeeded(_env.UtcNow);
        RecomputeAndArmTimer(_env.UtcNow);

        _pipeServer.Start();
        _log.TryWrite("INFO", $"Agent entering event loop (pid={Environment.ProcessId}).");
        _window.RunEventLoop(
            _timer,
            _ipcSignal.SafeWaitHandle.DangerousGetHandle(),
            OnTimerFired,
            DrainIpcQueue,
            _cts.Token);

        _log.TryWrite("INFO", $"Agent stopped cleanly (pid={Environment.ProcessId}).");
    }

    private async Task<AgentIpcResponse> EnqueueIpcAsync(AgentIpcRequest request, CancellationToken peer)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, peer);
        var cancellation = lifetime.Token;
        cancellation.ThrowIfCancellationRequested();

        long start = Stopwatch.GetTimestamp();
        var tcs = new TaskCompletionSource<AgentIpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        LinkedListNode<PendingIpcItem> node;
        lock (_ipcQueue)
        {
            node = _ipcQueue.AddLast(new PendingIpcItem(request, tcs));
        }

        using var registration = cancellation.Register(() =>
        {
            lock (_ipcQueue)
            {
                if (node.List is null) return;
                _ipcQueue.Remove(node);
                tcs.TrySetCanceled(cancellation);
            }
        });

        _ipcSignal.Set();
        var result = await tcs.Task.ConfigureAwait(false);
        var elapsed = Stopwatch.GetElapsedTime(start);
        if (elapsed >= TimeSpan.FromSeconds(2))
        {
            _errorLog.TryWrite("WARN", $"IPC {request.Command} took {elapsed.TotalMilliseconds:F0} ms (pid={Environment.ProcessId}).");
        }
        return result;
    }

    private void DrainIpcQueue()
    {
        while (true)
        {
            PendingIpcItem item;
            lock (_ipcQueue)
            {
                if (_ipcQueue.First is not { } first) break;
                item = first.Value;
                _ipcQueue.RemoveFirst();
            }

            try
            {
                var response = HandleIpcOnMainThread(item.Request);
                item.Completion.TrySetResult(response);
                if (item.Request.Command == AgentIpcCommand.RestoreOriginal && response.Ok)
                {
                    _cts.Cancel();
                    return;
                }
            }
            catch (Exception ex)
            {
                _errorLog.TryWrite("ERROR", $"IPC {item.Request.Command}: {ex}");
                item.Completion.TrySetResult(new AgentIpcResponse(false, ex.Message));
            }
        }

        if (Interlocked.Exchange(ref _stateFileDirty, 0) != 0)
        {
            RecomputeAndArmTimer(_env.UtcNow);
        }
    }

    internal AgentIpcResponse HandleIpcOnMainThread(AgentIpcRequest req)
    {
        DateTimeOffset nowUtc = _env.UtcNow;

        switch (req.Command)
        {
            case AgentIpcCommand.Ping:
                return new AgentIpcResponse(true, "pong", _modeState, _forcedSleep is not null, _paths.DataDir);

            case AgentIpcCommand.GetStatus:
                EvaluateModeExpiryIfNeeded(nowUtc);
                return new AgentIpcResponse(true, "ok", _modeState, _forcedSleep is not null, _paths.DataDir);

            case AgentIpcCommand.SetMode:
                return HandleSetModeCommand(req, nowUtc);

            case AgentIpcCommand.RestoreOriginal:
                _actions.RestoreOriginalSettings();
                return new AgentIpcResponse(true, "已恢复 Windows 原始电源设置并准备退出常驻。", _modeState, false, _paths.DataDir);

            default:
                return new AgentIpcResponse(false, $"未知命令：{req.Command}");
        }
    }

    private AgentIpcResponse HandleSetModeCommand(AgentIpcRequest req, DateTimeOffset nowUtc)
    {
        if (req.Mode == AgentMode.KeepRunning)
        {
            int hours = req.DurationHours ?? PowerPolicy.KeepRunningDefaultHours;
            if (!PowerModeCalculator.IsValidKeepRunningDuration(hours))
            {
                return new AgentIpcResponse(false, $"不支持的保持运行时长：{hours} 小时（范围 {PowerPolicy.KeepRunningMinHours}–{PowerPolicy.KeepRunningMaxHours} 小时，或 0 表示直到手动改回）。");
            }

            _modeState = ModeState.CreateKeepRunning(nowUtc, hours);
            _normalLidSleepDueUtc = null;
            ClearForcedSleep("switched to keep_running");
            _actions.PersistModeState(_modeState);
            _actions.ApplyPowerScheme(_modeState.ParsedMode, _forcedSleep is not null, hours == 0 ? "set keep_running indefinite" : $"set keep_running {hours}h");
            ScheduleCommuteCheckIfNeeded(nowUtc);
            RecomputeAndArmTimer(nowUtc);
            if (hours == 0)
            {
                _log.Info("Mode switched to keep_running (until manually reverted)");
                return new AgentIpcResponse(true, "已切换至保持运行模式（直到手动改回）。", _modeState, false, _paths.DataDir);
            }

            _log.Info($"Mode switched to keep_running for {hours}h (until {_modeState.RunUntilUtc:yyyy-MM-ddTHH:mm:ssZ})");
            return new AgentIpcResponse(true, $"已切换至保持运行模式（{hours} 小时）。", _modeState, false, _paths.DataDir);
        }

        _modeState = ModeState.CreateNormal(nowUtc);
        _commuteTempCheckDueUtc = null;
        _commuteTempReadDueUtc = null;
        _actions.PersistModeState(_modeState);
        _actions.ApplyPowerScheme(_modeState.ParsedMode, _forcedSleep is not null, "set normal");
        if (SleepGuardEngine.ShouldTriggerNormalLidCloseSleep(AgentMode.Normal, _lidClosed, _env.HasExternalActiveDisplay()))
        {
            _normalLidSleepDueUtc = nowUtc + PowerPolicy.NormalLidCloseSleepDelay;
        }
        RecomputeAndArmTimer(nowUtc);
        _log.Info("Mode switched to normal.");
        return new AgentIpcResponse(true, "已切换至普通模式。", _modeState, _forcedSleep is not null, _paths.DataDir);
    }

    internal void OnSystemEvent(PowerSystemEvent ev)
    {
        DateTimeOffset nowUtc = _env.UtcNow;
        try
        {
            switch (ev.Kind)
            {
                case PowerSystemEventKind.LidChanged:
                    HandleLidChanged(ev.Value == 0, nowUtc);
                    break;
                case PowerSystemEventKind.DisplayChanged:
                    HandleDisplayChanged(ev.Value != 0, nowUtc);
                    break;
                case PowerSystemEventKind.AcDcChanged:
                    HandleAcDcChanged(ev.Value == 0, nowUtc);
                    break;
                case PowerSystemEventKind.BatteryPercent:
                    HandleBatteryPercentChanged(ev.Value, nowUtc);
                    break;
                case PowerSystemEventKind.SessionLocked:
                    _wakeSummary.OnSessionLocked();
                    break;
                case PowerSystemEventKind.SessionUnlocked:
                    _wakeSummary.OnSessionUnlocked();
                    break;
                case PowerSystemEventKind.SessionEnding:
                    _log.TryWrite("INFO", $"Windows session ending (pid={Environment.ProcessId}, flags=0x{ev.Value:x}); exiting event loop.");
                    _cts.Cancel();
                    return;
            }

            RecomputeAndArmTimer(nowUtc);
        }
        catch (Exception ex)
        {
            _errorLog.Error(ex.ToString());
        }
    }

    private void HandleLidChanged(bool closed, DateTimeOffset nowUtc)
    {
        if (_lidClosed == closed)
        {
            return;
        }

        _lidClosed = closed;
        _log.Info($"Lid {(closed ? "closed" : "opened")}");

        if (closed)
        {
            _wakeSummary.MarkAwayStartIfNeeded(nowUtc, _batteryPercent);
            bool hasExt = _env.HasExternalActiveDisplay();
            if (SleepGuardEngine.ShouldTriggerNormalLidCloseSleep(_modeState.ParsedMode, true, hasExt))
            {
                _normalLidSleepDueUtc = nowUtc + PowerPolicy.NormalLidCloseSleepDelay;
            }
        }
        else
        {
            _normalLidSleepDueUtc = null;
            ClearForcedSleep("lid opened");
            if (_displayOn)
            {
                _wakeSummary.TriggerWakeSummaryIfAway(nowUtc, _batteryPercent);
            }
        }
    }

    private void HandleDisplayChanged(bool on, DateTimeOffset nowUtc)
    {
        if (_displayOn == on)
        {
            return;
        }

        _displayOn = on;
        _log.Info($"Display {(on ? "on" : "off")}");

        if (!on)
        {
            _wakeSummary.MarkAwayStartIfNeeded(nowUtc, _batteryPercent);
        }
        else if (!_lidClosed)
        {
            _wakeSummary.TriggerWakeSummaryIfAway(nowUtc, _batteryPercent);
        }
    }

    private void HandleAcDcChanged(bool acOnline, DateTimeOffset nowUtc)
    {
        if (_acOnline == acOnline)
        {
            return;
        }

        _acOnline = acOnline;
        _log.Info($"Power source changed: {(acOnline ? "AC" : "DC")}");
        _actions.ApplyWindowsPowerMode(_acOnline, _batteryPercent, "ac/dc changed");
        ScheduleCommuteCheckIfNeeded(nowUtc);
    }

    private void HandleBatteryPercentChanged(int percent, DateTimeOffset nowUtc)
    {
        int prev = _batteryPercent;
        _batteryPercent = percent;

        if (!_acOnline)
        {
            _actions.ApplyWindowsPowerMode(_acOnline, _batteryPercent, $"dc battery {percent}%");
        }

        bool historyStep = PowerModeCalculator.ShouldTriggerBatteryHistory(prev, percent);
        bool boostTargetReached =
            (_boostTargetTriggerCooldownUntilUtc is null || nowUtc >= _boostTargetTriggerCooldownUntilUtc.Value)
            && _scheduler.ShouldTriggerBoostTargetReached(_acOnline, percent);

        if (boostTargetReached)
        {
            _boostTargetTriggerCooldownUntilUtc = nowUtc.AddSeconds(15);
            _actions.TriggerEcTask($"冲高达标 {percent}%", nowUtc);
        }
        else if (historyStep)
        {
            _actions.TriggerEcTask($"电量 {percent}%", nowUtc);
        }
    }

    internal void OnTimerFired()
    {
        DateTimeOffset nowUtc = _env.UtcNow;
        try
        {
            if (_scheduler.IsTimerFrozen(nowUtc, out double driftSec))
            {
                _log.Info($"Timer frozen wake detected (drift={driftSec:F1}s, lidClosed={_lidClosed}, mode={_modeState.ParsedMode}, ac={_acOnline})");

                if (_forcedSleep is not null)
                {
                    ClearForcedSleep("woke from frozen sleep");
                }

                if (SleepGuardEngine.ShouldTriggerUnexpectedWakeFallback(true, _lidClosed, _modeState.ParsedMode, _acOnline))
                {
                    EnterForcedSleep("合盖意外唤醒兜底", nowUtc);
                }
            }

            // 1. 保持运行到期检查（SLP-02）
            if (EvaluateModeExpiryIfNeeded(nowUtc))
            {
                _actions.ApplyPowerScheme(_modeState.ParsedMode, _forcedSleep is not null, "keep_running expired");
                _actions.SendToastSafe("保持运行到期", "已回到普通模式：插电闲置 1 小时睡，用电池 15 分钟睡，合盖 1 分钟睡", tag: "mode");
                if (SleepGuardEngine.ShouldTriggerNormalLidCloseSleep(AgentMode.Normal, _lidClosed, _env.HasExternalActiveDisplay()))
                {
                    _normalLidSleepDueUtc = nowUtc + PowerPolicy.NormalLidCloseSleepDelay;
                }
            }

            // 2. 普通模式合盖 1 分钟到期（SLP-06）
            if (_normalLidSleepDueUtc.HasValue && nowUtc >= _normalLidSleepDueUtc.Value)
            {
                _normalLidSleepDueUtc = null;
                if (SleepGuardEngine.ShouldTriggerNormalLidCloseSleep(_modeState.ParsedMode, _lidClosed, _env.HasExternalActiveDisplay()))
                {
                    EnterForcedSleep("合盖 1 分钟", nowUtc);
                }
            }

            // 3. 通勤电池温度检查与 32 分钟闲置接管（SLP-05）
            ProcessCommuteChecks(nowUtc);

            // 4. 主动睡眠每 1 分钟检查与 2 分钟休眠兜底（SLP-10）
            ProcessForcedSleepTick(nowUtc);

            // 5. 检查冲高回落到期时间点，主动唤醒 EC 任务执行回落（CHG-02；15 秒冷却防落盘前每秒重入）
            if ((_boostRevertCooldownUntilUtc is null || nowUtc >= _boostRevertCooldownUntilUtc.Value)
                && _scheduler.IsBoostRevertDue(_acOnline, nowUtc))
            {
                _boostRevertCooldownUntilUtc = nowUtc.AddSeconds(15);
                _actions.TriggerEcTask("冲高到期回落检查", nowUtc);
            }

            RecomputeAndArmTimer(nowUtc);
        }
        catch (Exception ex)
        {
            _errorLog.Error(ex.ToString());
        }
    }

    private void ProcessCommuteChecks(DateTimeOffset nowUtc)
    {
        if (_commuteTempCheckDueUtc.HasValue && nowUtc >= _commuteTempCheckDueUtc.Value)
        {
            _commuteTempCheckDueUtc = null;
            if (_modeState.ParsedMode == AgentMode.KeepRunning && !_acOnline)
            {
                TimeSpan idle = _env.GetUserIdleDuration();
                if (SleepGuardEngine.ShouldTakeoverCommuteIdle(_modeState.ParsedMode, _acOnline, idle, _forcedSleep is not null))
                {
                    EnterForcedSleep("通勤电池闲置 32 分钟接管", nowUtc);
                }
                else
                {
                    _actions.TriggerEcTask("通勤查温", nowUtc);
                    _commuteTempReadDueUtc = nowUtc + PowerPolicy.CommuteTempReadDelayAfterTrigger;
                }

                _commuteTempCheckDueUtc = nowUtc + PowerPolicy.CommuteTempCheckInterval;
            }
        }

        if (_commuteTempReadDueUtc.HasValue && nowUtc >= _commuteTempReadDueUtc.Value)
        {
            _commuteTempReadDueUtc = null;
            if (_modeState.ParsedMode == AgentMode.KeepRunning && !_acOnline && _forcedSleep is null)
            {
                var state = AtomicFileStore.ReadJsonOrDefault<ChargeStateSnapshot>(_paths.StateJsonPath);
                TimeSpan idle = _env.GetUserIdleDuration();
                var decision = SleepGuardEngine.EvaluateCommuteTemperature(
                    state?.Ec.BatteryC,
                    state?.UpdatedAtUtc,
                    _lidClosed,
                    idle,
                    nowUtc);

                if (decision == CommuteTempDecision.TriggerOverheatSleep)
                {
                    EnterForcedSleep($"电池过热 {state!.Ec.BatteryC:F1} °C", nowUtc);
                }
                else if (decision == CommuteTempDecision.SkipDueToActiveUser)
                {
                    _log.Info($"Commute overheat ({state?.Ec.BatteryC:F1} C) skipped: lid open & active user (idle={idle.TotalSeconds:0}s)");
                }
            }
        }
    }

    private void ProcessForcedSleepTick(DateTimeOffset nowUtc)
    {
        if (_forcedSleep is null)
        {
            return;
        }

        TimeSpan idle = _env.GetUserIdleDuration();
        var tickAction = SleepGuardEngine.EvaluateForcedSleepTick(_forcedSleep, _lidClosed, idle, nowUtc);
        if (tickAction == ForcedSleepTickAction.AbortDueToUserActivity)
        {
            _log.Info($"Forced sleep aborted: lid open & user active (idle={idle.TotalSeconds:0}s)");
            ClearForcedSleep("user active abort");
        }
        else if (tickAction == ForcedSleepTickAction.TriggerHibernate)
        {
            _log.Warn($"Forced sleep timed out after 2 min (note=\"{_forcedSleep.TriggerNote}\"), invoking Hibernate fallback.");
            _wakeSummary.AddNote("2 分钟未入睡转休眠");
            if (!_actions.TryHibernate())
            {
                _forcedSleep = SleepGuardEngine.ResetAfterHibernateRejected(_forcedSleep, nowUtc);
            }
        }
    }

    private void RecomputeAndArmTimer(DateTimeOffset nowUtc) =>
        _scheduler.RecomputeAndArm(
            _modeState,
            _acOnline,
            _normalLidSleepDueUtc,
            _commuteTempCheckDueUtc,
            _commuteTempReadDueUtc,
            _forcedSleep is not null,
            nowUtc,
            _boostRevertCooldownUntilUtc);

    private void EnterForcedSleep(string note, DateTimeOffset nowUtc)
    {
        if (_forcedSleep is not null)
        {
            return;
        }

        _forcedSleep = new ForcedSleepState(nowUtc, note);
        _wakeSummary.AddNote(note);
        _log.Info($"Entering forced sleep (10s display / 15s sleep): {note}");
        _actions.ApplyPowerScheme(_modeState.ParsedMode, forcedSleepActive: true, $"forced sleep: {note}");
    }

    private void ClearForcedSleep(string reason)
    {
        if (_forcedSleep is null)
        {
            return;
        }

        _forcedSleep = null;
        _log.Info($"Cleared forced sleep ({reason})");
        _actions.ApplyPowerScheme(_modeState.ParsedMode, forcedSleepActive: false, $"clear forced sleep: {reason}");
    }

    private void ScheduleCommuteCheckIfNeeded(DateTimeOffset nowUtc)
    {
        if (_modeState.ParsedMode == AgentMode.KeepRunning && !_acOnline)
        {
            _commuteTempCheckDueUtc ??= nowUtc + PowerPolicy.CommuteTempCheckInterval;
        }
        else
        {
            _commuteTempCheckDueUtc = null;
            _commuteTempReadDueUtc = null;
        }
    }

    private bool EvaluateModeExpiryIfNeeded(DateTimeOffset nowUtc)
    {
        var (next, expired) = PowerModeCalculator.EvaluateModeExpiry(_modeState, nowUtc);
        if (expired)
        {
            _modeState = next;
            _commuteTempCheckDueUtc = null;
            _commuteTempReadDueUtc = null;
            _actions.PersistModeState(_modeState);
            _log.Info("KeepRunning expired; reverted to normal mode.");
        }

        return expired;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _stateWatcher.Dispose();
        _pipeServer.Dispose();
        _window.Dispose();
        _timer.Dispose();
        _ipcSignal.Dispose();
        _cts.Dispose();
    }
}
