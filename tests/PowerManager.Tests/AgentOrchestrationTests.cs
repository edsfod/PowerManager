using PowerManager.Agent;
using PowerManager.Core.Contracts;
using PowerManager.Core.Models;
using PowerManager.Core.Policy;
using PowerManager.Platform.Ipc;
using PowerManager.Platform.Storage;
using PowerManager.Platform.Win32;

namespace PowerManager.Tests;

public sealed class AgentOrchestrationTests : IDisposable
{
    private sealed class FakeAgentEnvironment : IAgentEnvironment
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        public bool AcOnline { get; set; } = true;
        public int BatteryPercent { get; set; } = 80;
        public bool ExternalDisplay { get; set; }
        public TimeSpan UserIdle { get; set; } = TimeSpan.FromMinutes(10);
        public bool SessionLocked { get; set; }

        public (bool? AcOnline, int? Percent) GetOsPowerStatus() => (AcOnline, BatteryPercent);
        public bool HasExternalActiveDisplay() => ExternalDisplay;
        public TimeSpan GetUserIdleDuration() => UserIdle;
        public bool IsSessionLocked() => SessionLocked;
    }

    private sealed class FakeAgentActions : IAgentSystemActions
    {
        public List<(AgentMode Mode, bool Forced, string Reason)> SchemeCalls { get; } = [];
        public List<(bool Ac, int Pct, string Reason)> PowerModeCalls { get; } = [];
        public List<string> EcTriggers { get; } = [];
        public List<(string Title, string Body, string Tag)> Toasts { get; } = [];
        public int HibernateCalls { get; private set; }
        public bool HibernateSucceeds { get; set; } = true;
        public ModeState? LastPersistedMode { get; private set; }

        public void EnsureOriginalSnapshot() { }
        public void ApplyPowerScheme(AgentMode mode, bool forcedSleepActive, string reason) => SchemeCalls.Add((mode, forcedSleepActive, reason));
        public void ApplyWindowsPowerMode(bool acOnline, int batteryPercent, string reason) => PowerModeCalls.Add((acOnline, batteryPercent, reason));
        public void RestoreOriginalSettings() { }
        public void PersistModeState(ModeState modeState) => LastPersistedMode = modeState;
        public void TriggerEcTask(string reason, DateTimeOffset nowUtc) => EcTriggers.Add(reason);
        public bool TryHibernate() { HibernateCalls++; return HibernateSucceeds; }
        public void SendToastSafe(string title, string body, string tag = "status") => Toasts.Add((title, body, tag));
    }

    private readonly string _tempDir;
    private readonly AppPaths _paths;

    public AgentOrchestrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"PowerManager-AgentTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _paths = new AppPaths(_tempDir);
        _paths.EnsureDirectoriesExist();
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // best-effort temp cleanup
        }
    }

    private void WriteBoostState(BoostState boost, DateTimeOffset nowUtc)
    {
        var snapshot = new ChargeStateSnapshot(
            UpdatedAtUtc: nowUtc,
            Ec: new EcTelemetry(true, boost.TargetStart, boost.TargetStop, null, null, 1500, 25, 33.0, null, 55.0),
            OsPower: new OsPowerSnapshot(true, 96),
            Boost: boost,
            Target: [boost.TargetStart, boost.TargetStop],
            Win: null,
            RunReason: "test");
        AtomicFileStore.WriteJsonAtomic(_paths.StateJsonPath, snapshot);
    }

    [Fact]
    public void AgentAlarmScheduler_DetectsBoostTargetReachedForNonMultipleOfFiveTarget()
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        using var timer = new WaitableTimerHandle();
        var scheduler = new AgentAlarmScheduler(_paths, timer);

        Assert.False(scheduler.ShouldTriggerBoostTargetReached(acOnline: true, batteryPercent: 97));

        var activeBoost = BoostState.Inactive with
        {
            Active = true,
            TargetStart = 92,
            TargetStop = 97,
            FullHoldMinutes = 60,
            DeadlineUtc = now.AddHours(4),
            FullSinceUtc = null,
            ReachedTarget = false
        };
        WriteBoostState(activeBoost, now);

        Assert.False(scheduler.ShouldTriggerBoostTargetReached(acOnline: true, batteryPercent: 96));
        Assert.True(scheduler.ShouldTriggerBoostTargetReached(acOnline: true, batteryPercent: 97));
        Assert.False(scheduler.ShouldTriggerBoostTargetReached(acOnline: false, batteryPercent: 97));

        WriteBoostState(activeBoost with { FullSinceUtc = now, ReachedTarget = true }, now);
        Assert.False(scheduler.ShouldTriggerBoostTargetReached(acOnline: true, batteryPercent: 97));
    }

    [Fact]
    public void AgentAlarmScheduler_ComputesEarliestAlarmAndClampsBoostCooldown()
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        using var timer = new WaitableTimerHandle();
        var scheduler = new AgentAlarmScheduler(_paths, timer);

        var boost = BoostState.Inactive with
        {
            Active = true,
            TargetStart = 90,
            TargetStop = 95,
            FullHoldMinutes = 60,
            DeadlineUtc = now.AddHours(3),
            FullSinceUtc = now.AddMinutes(-65), // overdue by 5 min
            ReachedTarget = true
        };
        WriteBoostState(boost, now);

        Assert.True(scheduler.IsBoostRevertDue(acOnline: true, now));

        // Cooldown prevents 1-second spin while overdue boost awaits state.json write
        var cooldownUntil = now.AddSeconds(15);
        scheduler.RecomputeAndArm(
            ModeState.CreateNormal(now),
            acOnline: true,
            normalLidSleepDueUtc: null,
            commuteTempCheckDueUtc: null,
            commuteTempReadDueUtc: null,
            forcedSleepActive: false,
            nowUtc: now,
            boostRevertCooldownUntilUtc: cooldownUntil);

        Assert.Equal(cooldownUntil, timer.ScheduledTargetUtc);

        // Normal lid sleep due sooner than boost deadline wins
        WriteBoostState(boost with { FullSinceUtc = now.AddMinutes(-5) }, now);
        var lidDue = now.AddMinutes(1);
        scheduler.RecomputeAndArm(
            ModeState.CreateNormal(now),
            acOnline: true,
            normalLidSleepDueUtc: lidDue,
            commuteTempCheckDueUtc: null,
            commuteTempReadDueUtc: null,
            forcedSleepActive: false,
            nowUtc: now);

        Assert.Equal(lidDue, timer.ScheduledTargetUtc);
        Assert.False(scheduler.IsTimerFrozen(lidDue.AddSeconds(10), out _));
        Assert.True(scheduler.IsTimerFrozen(lidDue.AddSeconds(45), out double drift));
        Assert.True(drift >= 45.0);
    }

    [Fact]
    public void WakeSummaryCoordinator_RespectsInitialLockedStateAndSkipsShortAway()
    {
        var log = new RotatingUtcLogger(_paths.AgentLogPath);
        var err = new RotatingUtcLogger(_paths.AgentErrorLogPath);
        var toasts = new List<(string Title, string Body, string Tag)>();
        using var cts = new CancellationTokenSource();

        var coordinator = new WakeSummaryCoordinator(
            log,
            err,
            (t, b, tag) => toasts.Add((t, b, tag)),
            cts.Token,
            initialSessionLocked: true);

        // Away < 1 minute -> suppressed immediately, zero toasts even after unlock
        var t0 = DateTimeOffset.UtcNow;
        coordinator.MarkAwayStartIfNeeded(t0, 80);
        coordinator.TriggerWakeSummaryIfAway(t0.AddSeconds(30), 80);
        coordinator.OnSessionUnlocked();
        Assert.Empty(toasts);
    }

    [Fact]
    public async Task AgentController_DryRunLoopHandlesIpcModeTransitionsAndCleanShutdown()
    {
        string pipeName = $"PowerManager.AgentTest.{Guid.NewGuid():N}";
        using var controller = new AgentController(_paths, pipeName, dryRun: true);
        var runTask = Task.Run(() => controller.Run());

        try
        {
            AgentIpcResponse? ping = null;
            for (int i = 0; i < 30; i++)
            {
                try
                {
                    ping = await AgentNamedPipeClient.SendAsync(new AgentIpcRequest(AgentIpcCommand.Ping), pipeName, timeoutMs: 500);
                    if (ping.Ok) break;
                }
                catch
                {
                    await Task.Delay(50);
                }
            }

            Assert.NotNull(ping);
            Assert.True(ping!.Ok);
            Assert.Equal("pong", ping.Message);

            var status = await AgentNamedPipeClient.SendAsync(new AgentIpcRequest(AgentIpcCommand.GetStatus), pipeName);
            Assert.True(status.Ok);
            Assert.Equal(AgentMode.Normal, status.ModeState!.ParsedMode);

            var invalidHours = await AgentNamedPipeClient.SendAsync(
                new AgentIpcRequest(AgentIpcCommand.SetMode, AgentMode.KeepRunning, 99), pipeName);
            Assert.False(invalidHours.Ok);

            var setRun = await AgentNamedPipeClient.SendAsync(
                new AgentIpcRequest(AgentIpcCommand.SetMode, AgentMode.KeepRunning, 4), pipeName);
            Assert.True(setRun.Ok);
            Assert.Equal(AgentMode.KeepRunning, setRun.ModeState!.ParsedMode);
            Assert.NotNull(setRun.ModeState.RunUntilUtc);

            var setIndef = await AgentNamedPipeClient.SendAsync(
                new AgentIpcRequest(AgentIpcCommand.SetMode, AgentMode.KeepRunning, PowerPolicy.KeepRunningIndefiniteHours), pipeName);
            Assert.True(setIndef.Ok);
            Assert.Null(setIndef.ModeState!.RunUntilUtc);

            var setNormal = await AgentNamedPipeClient.SendAsync(
                new AgentIpcRequest(AgentIpcCommand.SetMode, AgentMode.Normal), pipeName);
            Assert.True(setNormal.Ok);
            Assert.Equal(AgentMode.Normal, setNormal.ModeState!.ParsedMode);

            // RestoreOriginal in dry-run cleanly stops the event loop without touching Windows settings
            var restore = await AgentNamedPipeClient.SendAsync(new AgentIpcRequest(AgentIpcCommand.RestoreOriginal), pipeName);
            Assert.True(restore.Ok);
        }
        finally
        {
            await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void AgentController_NormalLidClose_1mDelay_ForcedSleep_2mHibernateAndRetry()
    {
        var env = new FakeAgentEnvironment();
        var actions = new FakeAgentActions { HibernateSucceeds = false };
        using var ctrl = new AgentController(_paths, $"PowerManager.Test.{Guid.NewGuid():N}", dryRun: false, actions, env);

        // Close lid without external display -> arms 1m delay, does NOT enter forced sleep immediately
        ctrl.OnSystemEvent(new PowerSystemEvent(PowerSystemEventKind.LidChanged, 0));
        Assert.False(ctrl.HandleIpcOnMainThread(new AgentIpcRequest(AgentIpcCommand.GetStatus)).ForcedSleepActive);

        // Advance +1 min -> enters forced sleep
        env.UtcNow = env.UtcNow.AddMinutes(1);
        ctrl.OnTimerFired();
        Assert.True(ctrl.HandleIpcOnMainThread(new AgentIpcRequest(AgentIpcCommand.GetStatus)).ForcedSleepActive);
        Assert.Contains(actions.SchemeCalls, c => c.Forced && c.Reason.Contains("合盖 1 分钟"));

        // Advance +1 min -> still in forced sleep, no hibernate yet
        env.UtcNow = env.UtcNow.AddMinutes(1);
        ctrl.OnTimerFired();
        Assert.Equal(0, actions.HibernateCalls);

        // Advance +1 min (total 2m in forced sleep) -> tries hibernate; rejected -> stays armed and retries after another 2m
        env.UtcNow = env.UtcNow.AddMinutes(1);
        ctrl.OnTimerFired();
        Assert.Equal(1, actions.HibernateCalls);

        actions.HibernateSucceeds = true;
        // ForcedSleepCheck fires every 1m while awake (jumping 2m in one hop would exceed the 30s frozen-wake drift threshold)
        env.UtcNow = env.UtcNow.AddMinutes(1);
        ctrl.OnTimerFired();
        Assert.Equal(1, actions.HibernateCalls);

        env.UtcNow = env.UtcNow.AddMinutes(1);
        ctrl.OnTimerFired();
        Assert.Equal(2, actions.HibernateCalls);

        // Opening lid clears forced sleep immediately
        ctrl.OnSystemEvent(new PowerSystemEvent(PowerSystemEventKind.LidChanged, 1));
        Assert.False(ctrl.HandleIpcOnMainThread(new AgentIpcRequest(AgentIpcCommand.GetStatus)).ForcedSleepActive);
    }

    [Fact]
    public void AgentController_KeepRunningExpiryWithLidClosed_UsesUnified1mDelayAndSendsModeToast()
    {
        var env = new FakeAgentEnvironment();
        var actions = new FakeAgentActions();
        using var ctrl = new AgentController(_paths, $"PowerManager.Test.{Guid.NewGuid():N}", dryRun: false, actions, env);

        ctrl.HandleIpcOnMainThread(new AgentIpcRequest(AgentIpcCommand.SetMode, AgentMode.KeepRunning, 2));
        ctrl.OnSystemEvent(new PowerSystemEvent(PowerSystemEventKind.LidChanged, 0));

        // 1m after lid close in KeepRunning -> stays awake (no forced sleep)
        env.UtcNow = env.UtcNow.AddMinutes(1);
        ctrl.OnTimerFired();
        Assert.False(ctrl.HandleIpcOnMainThread(new AgentIpcRequest(AgentIpcCommand.GetStatus)).ForcedSleepActive);

        // Exactly at 2h expiry -> reverts to Normal, sends mode Toast, schedules 1m delay (NOT 0s instant forced sleep!)
        env.UtcNow = env.UtcNow.AddHours(2);
        ctrl.OnTimerFired();
        var stAtExpiry = ctrl.HandleIpcOnMainThread(new AgentIpcRequest(AgentIpcCommand.GetStatus));
        Assert.Equal(AgentMode.Normal, stAtExpiry.ModeState!.ParsedMode);
        Assert.False(stAtExpiry.ForcedSleepActive);
        Assert.Contains(actions.Toasts, t => t.Tag == "mode");

        // +1 min later -> now enters forced sleep via unified normal lid-close path
        env.UtcNow = env.UtcNow.AddMinutes(1);
        ctrl.OnTimerFired();
        Assert.True(ctrl.HandleIpcOnMainThread(new AgentIpcRequest(AgentIpcCommand.GetStatus)).ForcedSleepActive);
    }

    [Fact]
    public void AgentController_CommuteOverheatAndIdleTakeover_FollowsSlp05Rules()
    {
        var env = new FakeAgentEnvironment { AcOnline = true, BatteryPercent = 70 };
        var actions = new FakeAgentActions();
        using var ctrl = new AgentController(_paths, $"PowerManager.Test.{Guid.NewGuid():N}", dryRun: false, actions, env);

        ctrl.HandleIpcOnMainThread(new AgentIpcRequest(AgentIpcCommand.SetMode, AgentMode.KeepRunning, 4));
        // Unplug -> schedules 3m commute temp check
        ctrl.OnSystemEvent(new PowerSystemEvent(PowerSystemEventKind.AcDcChanged, 1));

        // +3 min -> triggers EC temp probe
        env.UtcNow = env.UtcNow.AddMinutes(3);
        ctrl.OnTimerFired();
        Assert.Contains("通勤查温", actions.EcTriggers);

        // Write fresh 41.2C battery temp; lid open + active user (idle 30s) -> skipped
        var hotState = new ChargeStateSnapshot(
            UpdatedAtUtc: env.UtcNow.AddSeconds(5),
            Ec: new EcTelemetry(true, 75, 80, null, null, 0, 18, 41.2, null, 60.0),
            OsPower: new OsPowerSnapshot(false, 68),
            Boost: BoostState.Inactive,
            Target: [75, 80],
            Win: null,
            RunReason: "通勤查温");
        AtomicFileStore.WriteJsonAtomic(_paths.StateJsonPath, hotState);
        env.UserIdle = TimeSpan.FromSeconds(30);
        env.UtcNow = env.UtcNow.AddSeconds(10);
        ctrl.OnTimerFired();
        Assert.False(ctrl.HandleIpcOnMainThread(new AgentIpcRequest(AgentIpcCommand.GetStatus)).ForcedSleepActive);

        // Close lid + next 3m probe + 10s read with fresh 41.2C -> triggers overheat forced sleep!
        ctrl.OnSystemEvent(new PowerSystemEvent(PowerSystemEventKind.LidChanged, 0));
        env.UtcNow = env.UtcNow.AddMinutes(3);
        ctrl.OnTimerFired();
        AtomicFileStore.WriteJsonAtomic(_paths.StateJsonPath, hotState with { UpdatedAtUtc = env.UtcNow.AddSeconds(5) });
        env.UtcNow = env.UtcNow.AddSeconds(10);
        ctrl.OnTimerFired();
        Assert.True(ctrl.HandleIpcOnMainThread(new AgentIpcRequest(AgentIpcCommand.GetStatus)).ForcedSleepActive);
        Assert.Contains(actions.SchemeCalls, c => c.Forced && c.Reason.Contains("电池过热 41.2"));

        // Re-open lid clears forced sleep; idle >= 32 min triggers commute idle takeover
        ctrl.OnSystemEvent(new PowerSystemEvent(PowerSystemEventKind.LidChanged, 1));
        env.UserIdle = TimeSpan.FromMinutes(33);
        env.UtcNow = env.UtcNow.AddMinutes(3);
        ctrl.OnTimerFired();
        Assert.True(ctrl.HandleIpcOnMainThread(new AgentIpcRequest(AgentIpcCommand.GetStatus)).ForcedSleepActive);
        Assert.Contains(actions.SchemeCalls, c => c.Forced && c.Reason.Contains("32 分钟接管"));
    }

    [Fact]
    public void AgentController_NonMultipleOfFiveBoostTargetAndOverdueRevert_RespectCooldownWithZeroPolling()
    {
        var env = new FakeAgentEnvironment { AcOnline = true, BatteryPercent = 95 };
        var actions = new FakeAgentActions();
        using var ctrl = new AgentController(_paths, $"PowerManager.Test.{Guid.NewGuid():N}", dryRun: false, actions, env);

        var boost = BoostState.Inactive with
        {
            Active = true,
            TargetStart = 92,
            TargetStop = 97,
            FullHoldMinutes = 60,
            DeadlineUtc = env.UtcNow.AddHours(4),
            FullSinceUtc = null,
            ReachedTarget = false
        };
        WriteBoostState(boost, env.UtcNow);

        // 96% -> neither 5% step nor >= 97% -> 0 triggers
        ctrl.OnSystemEvent(new PowerSystemEvent(PowerSystemEventKind.BatteryPercent, 96));
        Assert.Empty(actions.EcTriggers);

        // 97% -> hits non-5% boost target -> immediately triggers EC task once!
        ctrl.OnSystemEvent(new PowerSystemEvent(PowerSystemEventKind.BatteryPercent, 97));
        Assert.Single(actions.EcTriggers);
        Assert.Contains("冲高达标 97%", actions.EcTriggers[0]);

        // 98% within 15s cooldown -> suppressed
        env.UtcNow = env.UtcNow.AddSeconds(5);
        ctrl.OnSystemEvent(new PowerSystemEvent(PowerSystemEventKind.BatteryPercent, 98));
        Assert.Single(actions.EcTriggers);

        // Overdue boost revert on timer -> triggers once, suppressed within 15s cooldown
        WriteBoostState(boost with { FullSinceUtc = env.UtcNow.AddMinutes(-65), ReachedTarget = true }, env.UtcNow);
        ctrl.OnTimerFired();
        Assert.Equal(2, actions.EcTriggers.Count);
        Assert.Equal("冲高到期回落检查", actions.EcTriggers[1]);

        env.UtcNow = env.UtcNow.AddSeconds(5);
        ctrl.OnTimerFired();
        Assert.Equal(2, actions.EcTriggers.Count);
    }

    [Fact]
    public void AgentController_FrozenTimerWakeWithLidClosed_TriggersUnexpectedWakeFallback()
    {
        var env = new FakeAgentEnvironment { AcOnline = false, BatteryPercent = 70 };
        var actions = new FakeAgentActions();
        using var ctrl = new AgentController(_paths, $"PowerManager.Test.{Guid.NewGuid():N}", dryRun: false, actions, env);

        // Close lid in normal mode -> arms 1m timer
        ctrl.OnSystemEvent(new PowerSystemEvent(PowerSystemEventKind.LidChanged, 0));
        // Jump +5 min (drift = 240s > 30s -> frozen wake detected!)
        env.UtcNow = env.UtcNow.AddMinutes(5);
        ctrl.OnTimerFired();

        Assert.True(ctrl.HandleIpcOnMainThread(new AgentIpcRequest(AgentIpcCommand.GetStatus)).ForcedSleepActive);
        Assert.Contains(actions.SchemeCalls, c => c.Forced && c.Reason.Contains("合盖意外唤醒兜底"));
    }
}
