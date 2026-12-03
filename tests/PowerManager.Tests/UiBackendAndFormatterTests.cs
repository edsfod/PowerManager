using System.Text.Json;
using PowerManager.Core.Contracts;
using PowerManager.Core.Models;
using PowerManager.Core.Policy;
using PowerManager.Platform.Ipc;
using PowerManager.Platform.Storage;
using PowerManager.UI;

namespace PowerManager.Tests;

public sealed class UiBackendAndFormatterTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AppPaths _paths;

    public UiBackendAndFormatterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"PowerManager-UiTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _paths = new AppPaths(_tempDir);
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

    private static ChargeStateSnapshot CreateSnapshot(
        DateTimeOffset updatedUtc,
        bool osAc,
        int osPct,
        int? chargeMa,
        bool winCharging,
        int chargeMw = 0,
        int dischargeMw = 0,
        BoostState? boost = null) =>
        new(
            UpdatedAtUtc: updatedUtc,
            Ec: new EcTelemetry(
                HwOk: true,
                HwStart: PowerPolicy.DefaultChargeStartPercent,
                HwStop: PowerPolicy.DefaultChargeStopPercent,
                ChargeModeRaw: null,
                ResumeFlagRaw: null,
                ChargeMa: chargeMa,
                SystemW: 22,
                BatteryC: 32.5,
                SensorsC: null,
                HottestC: 58.0),
            OsPower: new OsPowerSnapshot(osAc, osPct),
            Boost: boost ?? BoostState.Inactive,
            Target: [PowerPolicy.DefaultChargeStartPercent, PowerPolicy.DefaultChargeStopPercent],
            Win: new WindowsBatteryTelemetry(
                Online: osAc,
                Charging: winCharging,
                ChargeMw: chargeMw,
                DischargeMw: dischargeMw,
                RemainingMwh: 50000,
                FullMwh: 68000),
            RunReason: "test");

    [Fact]
    public void BuildBatteryView_UnpluggedZeroesGhostChargeCurrentAndClearsSlowFlag()
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var stale = CreateSnapshot(now.AddMinutes(-5), osAc: true, osPct: 60, chargeMa: 448, winCharging: true, chargeMw: 7200);
        var live = new WindowsBatteryTelemetry(
            Online: false, Charging: false, ChargeMw: 0, DischargeMw: 14500, RemainingMwh: 42000, FullMwh: 68000);

        var view = UiStateFormatter.BuildBatteryView(acOnline: false, pct: 60, stale, now, liveWin: live);

        Assert.False(view.Ac);
        Assert.Equal(0, view.ChargeMa);
        Assert.False(view.Slow);
        Assert.Contains("放电 14.5 W", view.Flow);
    }

    [Fact]
    public void BuildBatteryView_LiveChargingTakesPrecedenceOverStaleStateWin()
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var stale = CreateSnapshot(now.AddMinutes(-10), osAc: true, osPct: 55, chargeMa: 500, winCharging: false, chargeMw: 0);
        var live = new WindowsBatteryTelemetry(
            Online: true, Charging: true, ChargeMw: 35200, DischargeMw: 0, RemainingMwh: 40000, FullMwh: 68000);

        var view = UiStateFormatter.BuildBatteryView(acOnline: true, pct: 55, stale, now, liveWin: live);

        Assert.True(view.Ac);
        Assert.True(view.Slow);
        Assert.Equal(500, view.ChargeMa);
        Assert.Contains("正在充电 35.2 W", view.Flow);
        Assert.Equal(10, view.ReadAgeMinutes);
    }

    [Fact]
    public void BuildBatteryView_SlowFlagSuppressedWhenStateJsonWasOnBattery()
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        var stale = CreateSnapshot(now.AddMinutes(-2), osAc: false, osPct: 55, chargeMa: 300, winCharging: false);
        var live = new WindowsBatteryTelemetry(
            Online: true, Charging: true, ChargeMw: 45000, DischargeMw: 0, RemainingMwh: 40000, FullMwh: 68000);

        var view = UiStateFormatter.BuildBatteryView(acOnline: true, pct: 55, stale, now, liveWin: live);

        Assert.False(view.Slow);
    }

    [Theory]
    [InlineData("Auto-reverted to 75-80%: Held >= 95% on AC for 60 minutes", "上次冲高已回落：充到 95% 后插电保持满 60 分钟")]
    [InlineData("Auto-reverted to 75-80%: Unplugged for >= 5 minutes before reaching target", "上次冲高已回落：没充到就拔电满 5 分钟")]
    [InlineData("Auto-reverted to 75-80%: Unplugged after reaching 100%", "上次冲高已回落：充到 100% 后拔了电")]
    [InlineData("Auto-reverted to 75-80%: Max boost duration (4h) elapsed", "上次冲高已回落：到了最长 4 小时")]
    [InlineData("Manually cancelled by user (reverted to 75%-80%)", "上次冲高已手动取消")]
    [InlineData("Unrelated reason", "")]
    [InlineData(null, "")]
    public void TranslateRevertReason_MapsAllKnownReasons(string? raw, string expected)
    {
        Assert.Equal(expected, UiStateFormatter.TranslateRevertReason(raw));
    }

    [Fact]
    public void BuildModeView_HandlesNormalTimedIndefiniteAndExpired()
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

        var normal = UiStateFormatter.BuildModeView(ModeState.CreateNormal(now), prefHours: 8, now);
        Assert.Equal("normal", normal.Mode);
        Assert.Equal(8, normal.Hours);

        var timedState = new ModeState(ModeState.ModeKeepRunningValue, RunUntilUtc: now.AddHours(3), ChangedAtUtc: now.AddHours(-1));
        var timed = UiStateFormatter.BuildModeView(timedState, prefHours: 12, now);
        Assert.Equal("run", timed.Mode);
        Assert.Equal(4, timed.Hours);
        Assert.NotNull(timed.Until);
        Assert.NotNull(timed.Left);
        Assert.NotNull(timed.RunUntilUtc);

        var indefState = ModeState.CreateKeepRunning(now.AddHours(-1), PowerPolicy.KeepRunningIndefiniteHours);
        var indef = UiStateFormatter.BuildModeView(indefState, prefHours: 12, now);
        Assert.Equal("run", indef.Mode);
        Assert.Equal(PowerPolicy.KeepRunningIndefiniteHours, indef.Hours);
        Assert.Null(indef.RunUntilUtc);

        var expiredState = new ModeState(ModeState.ModeKeepRunningValue, RunUntilUtc: now.AddMinutes(-1), ChangedAtUtc: now.AddHours(-5));
        var expired = UiStateFormatter.BuildModeView(expiredState, prefHours: 6, now);
        Assert.Equal("normal", expired.Mode);
        Assert.Equal(6, expired.Hours);
    }

    [Fact]
    public async Task UiBackendService_DryRunBoostAndRefreshWriteIsolatedRequestsOnly()
    {
        var backend = new UiBackendService(_paths, $"PowerManager.Test.{Guid.NewGuid():N}", dryRun: true);

        var invalid = await backend.RequestBoostAsync(target: 50, holdMinutes: 60, maxHours: 4);
        Assert.False(invalid.Ok);
        Assert.False(Directory.Exists(_paths.RequestsDir));

        var valid = await backend.RequestBoostAsync(target: 95, holdMinutes: 60, maxHours: 4);
        Assert.True(valid.Ok);
        Assert.Single(Directory.GetFiles(_paths.RequestsDir, "*.json"));

        var refresh = await backend.RefreshEcAsync();
        Assert.True(refresh.Ok);
        Assert.Equal(2, Directory.GetFiles(_paths.RequestsDir, "*.json").Length);

        var cancelBoost = await backend.CancelBoostAsync();
        Assert.True(cancelBoost.Ok);
        Assert.Equal(3, Directory.GetFiles(_paths.RequestsDir, "*.json").Length);

        await backend.TriggerBackgroundEcRefreshOnOpenAsync();
        Assert.Equal(3, Directory.GetFiles(_paths.RequestsDir, "*.json").Length);
    }

    [Fact]
    public async Task UiBackendService_CommunicatesWithLoopbackPipeForStateAndSetMode()
    {
        string pipeName = $"PowerManager.UiPipe.{Guid.NewGuid():N}";
        var currentMode = ModeState.CreateNormal(DateTimeOffset.UtcNow);

        using var server = new AgentNamedPipeServer(
            (req, _) =>
            {
                if (req.Command == AgentIpcCommand.SetMode)
                {
                    currentMode = req.Mode == AgentMode.KeepRunning
                        ? ModeState.CreateKeepRunning(DateTimeOffset.UtcNow, req.DurationHours ?? PowerPolicy.KeepRunningDefaultHours)
                        : ModeState.CreateNormal(DateTimeOffset.UtcNow);
                    return Task.FromResult(new AgentIpcResponse(true, "ok", currentMode, false, _paths.DataDir));
                }

                return Task.FromResult(new AgentIpcResponse(true, "ok", currentMode, false, _paths.DataDir));
            },
            pipeName);
        server.Start();

        var backend = new UiBackendService(_paths, pipeName, dryRun: true);
        var state1 = await backend.GetStateAsync();
        Assert.True(state1.Agent);
        Assert.Equal("normal", state1.Mode.Mode);

        var setRun = await backend.SetModeAsync("run", 4);
        Assert.True(setRun.Ok);

        var state2 = await backend.GetStateAsync();
        Assert.Equal("run", state2.Mode.Mode);
        Assert.Equal(4, state2.Mode.Hours);

        var setNormal = await backend.SetModeAsync("normal", null);
        Assert.True(setNormal.Ok);
        var state3 = await backend.GetStateAsync();
        Assert.Equal("normal", state3.Mode.Mode);
    }

    [Fact]
    public async Task UiBackendService_SetModeAutoStartsAgentAndRetriesOnInitialConnectTimeout()
    {
        string pipeName = $"PowerManager.UiAutoStart.{Guid.NewGuid():N}";
        AgentNamedPipeServer? lazyServer = null;
        int startTriggers = 0;

        try
        {
            var backend = new UiBackendService(
                _paths,
                pipeName,
                dryRun: false,
                triggerTaskAsync: (taskName, _) =>
                {
                    if (taskName == IpcConstants.AgentTaskName)
                    {
                        startTriggers++;
                        lazyServer = new AgentNamedPipeServer(
                            (req, _) => Task.FromResult(new AgentIpcResponse(true, "ok", ModeState.CreateKeepRunning(DateTimeOffset.UtcNow, 4), false, _paths.DataDir)),
                            pipeName);
                        lazyServer.Start();
                        return Task.FromResult<(bool, string?)>((true, null));
                    }

                    return Task.FromResult<(bool, string?)>((false, "unexpected task"));
                },
                connectTimeoutMs: 150,
                responseTimeoutMs: 1000);

            var res = await backend.SetModeAsync("run", 4);
            Assert.True(res.Ok);
            Assert.Equal(1, startTriggers);
        }
        finally
        {
            lazyServer?.Dispose();
        }
    }

    [Fact]
    public async Task UiBackendService_RefreshEcAndUiOpen_HandlesSuccessTimeoutFailureAndThrottle()
    {
        string pipeName = $"PowerManager.UiEc.{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;

        // 1. Trigger succeeds but state.json never updates -> returns Ok=false (no fake success) & logs WARN
        var backendTimeout = new UiBackendService(
            _paths,
            pipeName,
            dryRun: false,
            triggerTaskAsync: (_, _) => Task.FromResult<(bool, string?)>((true, null)),
            ecWaitTimeout: TimeSpan.FromMilliseconds(150),
            connectTimeoutMs: 100);
        var timedOut = await backendTimeout.RefreshEcAsync();
        Assert.False(timedOut.Ok);
        Assert.Contains("未收到新读数", timedOut.Msg);
        Assert.True(File.Exists(_paths.UiErrorLogPath));

        // 2. Trigger returns Started=false -> returns Ok=false immediately
        var backendFail = new UiBackendService(
            _paths,
            pipeName,
            dryRun: false,
            triggerTaskAsync: (_, _) => Task.FromResult<(bool, string?)>((false, "Task disabled")),
            ecWaitTimeout: TimeSpan.FromMilliseconds(150));
        var failed = await backendFail.CancelBoostAsync();
        Assert.False(failed.Ok);
        Assert.Contains("Task disabled", failed.Msg);

        // 3. Trigger consumes request + advances state.json -> RefreshEcAsync returns Ok=true
        var backendOk = new UiBackendService(
            _paths,
            pipeName,
            dryRun: false,
            triggerTaskAsync: (_, _) =>
            {
                _ = AtomicFileStore.ConsumeEcRequests(_paths);
                AtomicFileStore.WriteJsonAtomic(_paths.StateJsonPath, CreateSnapshot(DateTimeOffset.UtcNow, true, 79, 0, false));
                return Task.FromResult<(bool, string?)>((true, null));
            },
            ecWaitTimeout: TimeSpan.FromSeconds(2));
        var ok = await backendOk.RefreshEcAsync();
        Assert.True(ok.Ok);

        // 4. Background ui-open refresh skips when state.json was updated < 10s ago, fires when stale
        int bgTriggers = 0;
        var backendBg = new UiBackendService(
            _paths,
            pipeName,
            dryRun: false,
            triggerTaskAsync: (_, _) => { bgTriggers++; return Task.FromResult<(bool, string?)>((true, null)); });
        await backendBg.TriggerBackgroundEcRefreshOnOpenAsync();
        Assert.Equal(0, bgTriggers);

        AtomicFileStore.WriteJsonAtomic(_paths.StateJsonPath, CreateSnapshot(now.AddMinutes(-2), true, 79, 0, false));
        await backendBg.TriggerBackgroundEcRefreshOnOpenAsync();
        Assert.Equal(1, bgTriggers);
    }

    [Fact]
    public async Task UiBackendService_GetStateReportsAgentBusyOnResponseTimeoutAndLogsRecovery()
    {
        string pipeName = $"PowerManager.UiBusy.{Guid.NewGuid():N}";
        bool slow = true;
        using var server = new AgentNamedPipeServer(
            async (_, ct) =>
            {
                if (slow)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                }

                return new AgentIpcResponse(true, "ok", ModeState.CreateNormal(DateTimeOffset.UtcNow), false, _paths.DataDir);
            },
            pipeName);
        server.Start();

        var backend = new UiBackendService(
            _paths,
            pipeName,
            dryRun: true,
            triggerTaskAsync: null,
            connectTimeoutMs: 500,
            responseTimeoutMs: 200);

        var busyState = await backend.GetStateAsync();
        Assert.False(busyState.Agent);
        Assert.True(busyState.AgentBusy);

        slow = false;
        var recovered = await backend.GetStateAsync();
        Assert.True(recovered.Agent);
        Assert.False(recovered.AgentBusy);
        Assert.Contains("GetStatus recovered", File.ReadAllText(_paths.UiErrorLogPath));
    }

    [Fact]
    public async Task WebRpcBridge_RoutesCoreMethodsAndRejectsUnknownOrMalformed()
    {
        var backend = new UiBackendService(_paths, $"PowerManager.Test.{Guid.NewGuid():N}", dryRun: true);
        bool? expandedArg = null;
        bool closed = false;
        bool smoked = false;
        var bridge = new WebRpcBridge(
            backend,
            onSetExpanded: v => expandedArg = v,
            onCloseWindow: () => closed = true,
            onSmokeReady: () => smoked = true);

        Assert.Null(await bridge.HandleMessageAsync("{not json"));

        string? expResp = await bridge.HandleMessageAsync("""{"id":1,"method":"set_expanded","params":{"expanded":true}}""");
        Assert.NotNull(expResp);
        Assert.True(expandedArg);
        Assert.True(backend.GetRulesExpandedPref());

        string? closeResp = await bridge.HandleMessageAsync("""{"id":2,"method":"close_window"}""");
        Assert.NotNull(closeResp);
        Assert.True(closed);

        string? smokeResp = await bridge.HandleMessageAsync("""{"id":3,"method":"smoke_ready"}""");
        Assert.NotNull(smokeResp);
        Assert.True(smoked);

        string? cancelBoostResp = await bridge.HandleMessageAsync("""{"id":4,"method":"cancel_boost"}""");
        Assert.NotNull(cancelBoostResp);
        using (var cancelDoc = JsonDocument.Parse(cancelBoostResp))
        {
            Assert.True(cancelDoc.RootElement.GetProperty("result").GetProperty("ok").GetBoolean());
        }

        string? unknownResp = await bridge.HandleMessageAsync("""{"id":5,"method":"no_such_method"}""");
        Assert.NotNull(unknownResp);
        using var doc = JsonDocument.Parse(unknownResp);
        Assert.True(doc.RootElement.TryGetProperty("error", out var err));
        Assert.Contains("no_such_method", err.GetString());
    }

    [Fact]
    public void EmbeddedWebAssets_InlinesProductionAssetsAndExcludesMockAndTestCode()
    {
        string html = EmbeddedWebAssets.BuildInlineHtml();

        Assert.DoesNotContain("<link rel=\"stylesheet\" href=\"styles.css\">", html);
        Assert.DoesNotContain("<script src=\"mock.js\"></script>", html);
        Assert.DoesNotContain("<script src=\"app.js\"></script>", html);
        Assert.DoesNotContain("function createPowerManagerMockHost", html);
        Assert.DoesNotContain("__pmAuditLayout", html);
        Assert.Contains("function render(s)", html);
    }

    [Fact]
    public void ExportUiFixtures_GeneratesValidRealUiStateViews()
    {
        var scenarios = UiFixtureFactory.BuildAllScenarios(DateTimeOffset.UtcNow);
        Assert.Contains("normal", scenarios.Keys);
        Assert.Contains("boost+slow", scenarios.Keys);
        Assert.Contains("run+forced", scenarios.Keys);
        Assert.Contains("run+forced+boost", scenarios.Keys);
        Assert.True(scenarios["boost"].Boost.Active);
        Assert.Equal(PowerPolicy.BoostMaxHoursDefault, scenarios["boost"].Boost.MaxHours);
        Assert.True(scenarios["boost+slow"].Boost.Active);
        Assert.True(scenarios["boost+slow"].Battery.Slow);
        Assert.Equal(85, scenarios["boost+slow"].Boost.Target);
        Assert.True(scenarios["slow"].Battery.Slow);
        Assert.Equal("run", scenarios["run+forced"].Mode.Mode);
        Assert.True(scenarios["run+forced"].ForcedSleep);
        Assert.NotEmpty(scenarios["run+forced"].Battery.Last);
        Assert.False(scenarios["offline"].Agent);
        Assert.True(scenarios["offline"].Battery.ReadAgeMinutes >= 30);

        string? exportPath = Environment.GetEnvironmentVariable("PM_EXPORT_UI_FIXTURES");
        if (!string.IsNullOrWhiteSpace(exportPath))
        {
            string? dir = Path.GetDirectoryName(exportPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(scenarios, WebRpcBridge.JsonOpts);
            File.WriteAllText(exportPath, json);
        }
    }
}
