using PowerManager.Core.Abstractions;
using PowerManager.Core.Contracts;
using PowerManager.Core.Models;
using PowerManager.Platform.Storage;

namespace PowerManager.Tests;

public sealed class BatteryChargeAndCliTests : IDisposable
{
    private sealed class FakeChargeHardwareAdapter : IChargeHardwareAdapter
    {
        public ChargeThresholds? CurrentThresholds { get; set; } = ChargeThresholds.Default;
        public List<ChargeThresholds> Writes { get; } = [];
        public List<int[]> ProbedSensorSets { get; } = [];
        public bool ThrowMismatchOnWrite { get; set; }
        public Dictionary<int, double> SensorReadings { get; set; } = new()
        {
            [0] = 68.0, [5] = 55.0, [7] = 41.0, [8] = 39.0
        };

        public ChargeThresholds? ReadChargeThresholds() => CurrentThresholds;

        public void WriteChargeThresholdsAndVerify(ChargeThresholds target)
        {
            if (ThrowMismatchOnWrite)
            {
                throw new EcThresholdMismatchException(target, CurrentThresholds);
            }

            Writes.Add(target);
            CurrentThresholds = target;
        }

        public EcTelemetry ReadEcTelemetry(IReadOnlyCollection<byte>? sensorIndices = null, ChargeThresholds? knownThresholds = null)
        {
            int[] probed = sensorIndices is null ? [.. Enumerable.Range(0, 16)] : [.. sensorIndices.Select(b => (int)b)];
            ProbedSensorSets.Add(probed);
            var sensors = new Dictionary<string, double>();
            foreach (int idx in probed)
            {
                if (SensorReadings.TryGetValue(idx, out double temp))
                {
                    sensors[idx.ToString()] = temp;
                }
            }

            var hw = knownThresholds ?? CurrentThresholds;
            return new EcTelemetry(
                HwOk: hw is not null,
                HwStart: hw?.Start,
                HwStop: hw?.Stop,
                ChargeModeRaw: null,
                ResumeFlagRaw: null,
                ChargeMa: 1200,
                SystemW: 24,
                BatteryC: 33.2,
                SensorsC: sensors,
                HottestC: sensors.Count > 0 ? sensors.Values.Max() : null);
        }

        public WindowsBatteryTelemetry? ReadWindowsBatteryTelemetry() =>
            new(Online: true, Charging: true, ChargeMw: 28000, DischargeMw: 0, RemainingMwh: 48000, FullMwh: 68000);
    }

    private readonly string _tempDir;
    private readonly AppPaths _paths;

    public BatteryChargeAndCliTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"PowerManager-CliTests-{Guid.NewGuid():N}");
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

    [Fact]
    public void BatteryCharge_ResolveEffectiveBoostAction_LatestQueuedRequestWins()
    {
        var t0 = DateTimeOffset.UtcNow;
        var boost = new BoostRequest(95, 60, 4);
        var boostReq = new EcTaskRequest(EcTaskRequestKind.Boost, "ui-boost", boost, t0);
        var cancelReq = new EcTaskRequest(EcTaskRequestKind.CancelBoost, "ui-cancel", null, t0.AddSeconds(1));
        var triggerReq = new EcTaskRequest(EcTaskRequestKind.Trigger, "ui-refresh", null, t0.AddSeconds(2));

        // Cancel after Boost -> cancels boost (ignoring trailing Trigger)
        var (effBoost1, effCancel1) = PowerManager.BatteryCharge.Program.ResolveEffectiveBoostAction(
            null, false, [boostReq, cancelReq, triggerReq]);
        Assert.Null(effBoost1);
        Assert.True(effCancel1);

        // Boost after Cancel -> starts boost
        var (effBoost2, effCancel2) = PowerManager.BatteryCharge.Program.ResolveEffectiveBoostAction(
            null, false, [cancelReq, boostReq, triggerReq]);
        Assert.Equal(boost, effBoost2);
        Assert.False(effCancel2);

        // CLI --cancel-boost overrides queued requests
        var (effBoost3, effCancel3) = PowerManager.BatteryCharge.Program.ResolveEffectiveBoostAction(
            null, true, [boostReq]);
        Assert.Null(effBoost3);
        Assert.True(effCancel3);
    }

    [Fact]
    public void BatteryCharge_Main_HandlesDryRunAndRejectsConflictingArgs()
    {
        int rcDry = PowerManager.BatteryCharge.Program.Main(["--data-dir", _tempDir, "--dry-run"]);
        Assert.Equal(0, rcDry);

        int rcCancelDry = PowerManager.BatteryCharge.Program.Main(["--data-dir", _tempDir, "--cancel-boost", "--dry-run"]);
        Assert.Equal(0, rcCancelDry);

        int rcConflict = PowerManager.BatteryCharge.Program.Main(["--data-dir", _tempDir, "--boost", "95", "--cancel-boost", "--dry-run"]);
        Assert.Equal(1, rcConflict);

        int rcInvalid = PowerManager.BatteryCharge.Program.Main(["--data-dir", _tempDir, "--boost", "50", "--dry-run"]);
        Assert.Equal(1, rcInvalid);
    }

    [Fact]
    public async Task Pmctl_Main_ValidatesSubcommandsDryRunAndErrors()
    {
        Assert.Equal(0, await PowerManager.Cli.Program.Main(["--help"]));
        Assert.Equal(0, await PowerManager.Cli.Program.Main(["paths", "--data-dir", _tempDir]));
        Assert.Equal(0, await PowerManager.Cli.Program.Main(["boost", "95", "--hold-min", "60", "--max-hours", "4", "--data-dir", _tempDir, "--dry-run"]));
        Assert.Equal(0, await PowerManager.Cli.Program.Main(["boost", "cancel", "--data-dir", _tempDir, "--dry-run"]));

        Assert.Equal(1, await PowerManager.Cli.Program.Main(["boost", "50", "--data-dir", _tempDir, "--dry-run"]));
        Assert.Equal(1, await PowerManager.Cli.Program.Main(["mode", "keep-running", "--hours", "99", "--pipe-name", "PowerManager.NoPipe"]));
        Assert.Equal(1, await PowerManager.Cli.Program.Main(["unknown-cmd"]));

        // restore-original --dry-run offline reads original.json cleanly
        var orig = new OriginalPowerSettings(
            new OriginalPowerBucket(900, 3600, 1, 1),
            new OriginalPowerBucket(300, 900, 1, 1),
            DateTimeOffset.UtcNow);
        AtomicFileStore.WriteJsonAtomic(_paths.OriginalJsonPath, orig);
        Assert.Equal(0, await PowerManager.Cli.Program.Main([
            "restore-original", "--data-dir", _tempDir, "--pipe-name", $"PowerManager.NoPipe.{Guid.NewGuid():N}", "--dry-run"
        ]));
    }

    [Fact]
    public void BatteryCharge_Execute_SkipsWriteWhenBaselineMatchesAndUsesFastPathOnRapidSecondRun()
    {
        var adapter = new FakeChargeHardwareAdapter { CurrentThresholds = ChargeThresholds.Default };
        var clock = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

        // Run #1: already 75-80% -> no write, full 16-sensor discovery, writes state.json & history.log
        int rc1 = PowerManager.BatteryCharge.Program.Execute(
            ["--data-dir", _tempDir, "--reason", "first-run"],
            adapter,
            () => (true, 79),
            () => clock);
        Assert.Equal(0, rc1);
        Assert.Empty(adapter.Writes);
        Assert.Equal(16, adapter.ProbedSensorSets[0].Length);
        var s1 = AtomicFileStore.ReadJsonOrDefault<ChargeStateSnapshot>(_paths.StateJsonPath);
        Assert.NotNull(s1);
        Assert.Equal(4, s1!.Ec.SensorsC!.Count);
        Assert.True(File.Exists(_paths.HistoryLogPath));

        // Run #2 (20s later): fast-path probes only top-2 hottest sensors (0, 5) and merges slow sensors (7, 8)
        clock = clock.AddSeconds(20);
        int rc2 = PowerManager.BatteryCharge.Program.Execute(
            ["--data-dir", _tempDir, "--reason", "fast-refresh"],
            adapter,
            () => (true, 79),
            () => clock);
        Assert.Equal(0, rc2);
        Assert.Equal(2, adapter.ProbedSensorSets[1].Length);
        var s2 = AtomicFileStore.ReadJsonOrDefault<ChargeStateSnapshot>(_paths.StateJsonPath);
        Assert.Equal(4, s2!.Ec.SensorsC!.Count);

        // --status reads state.json cleanly
        int rcStatus = PowerManager.BatteryCharge.Program.Execute(
            ["--data-dir", _tempDir, "--status"],
            adapter,
            () => (true, 79),
            () => clock);
        Assert.Equal(0, rcStatus);
    }

    [Fact]
    public void BatteryCharge_Execute_ProcessesQueuedBoostThenCancelBoostAndHandlesWriteMismatchExitCode2()
    {
        var adapter = new FakeChargeHardwareAdapter { CurrentThresholds = ChargeThresholds.Default };
        var clock = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

        // Queue Boost(98, 60, 4) -> writes 93-98% and consumes request file
        AtomicFileStore.WriteEcRequestAtomic(
            _paths,
            new EcTaskRequest(EcTaskRequestKind.Boost, "ui-boost", new BoostRequest(98, 60, 4), clock));
        int rcBoost = PowerManager.BatteryCharge.Program.Execute(
            ["--data-dir", _tempDir],
            adapter,
            () => (true, 80),
            () => clock);
        Assert.Equal(0, rcBoost);
        Assert.Single(adapter.Writes);
        Assert.Equal(new ChargeThresholds(93, 98), adapter.Writes[0]);
        Assert.Empty(Directory.GetFiles(_paths.RequestsDir, "*.json"));
        var afterBoost = AtomicFileStore.ReadJsonOrDefault<ChargeStateSnapshot>(_paths.StateJsonPath);
        Assert.True(afterBoost!.Boost.Active);

        // Queue CancelBoost -> immediately writes back 75-80% and logs WRITE in ec.log
        clock = clock.AddMinutes(5);
        AtomicFileStore.WriteEcRequestAtomic(
            _paths,
            new EcTaskRequest(EcTaskRequestKind.CancelBoost, "ui-cancel-boost", null, clock));
        int rcCancel = PowerManager.BatteryCharge.Program.Execute(
            ["--data-dir", _tempDir],
            adapter,
            () => (true, 85),
            () => clock);
        Assert.Equal(0, rcCancel);
        Assert.Equal(2, adapter.Writes.Count);
        Assert.Equal(ChargeThresholds.Default, adapter.Writes[1]);
        var afterCancel = AtomicFileStore.ReadJsonOrDefault<ChargeStateSnapshot>(_paths.StateJsonPath);
        Assert.False(afterCancel!.Boost.Active);
        Assert.Contains("Manually cancelled by user", afterCancel.Boost.LastReason);
        Assert.Contains("WRITE 75-80", File.ReadAllText(_paths.EcLogPath));

        // Mismatch on write returns exit code 2 and writes MISMATCH to ec.log + error.log
        adapter.CurrentThresholds = new ChargeThresholds(95, 100);
        adapter.ThrowMismatchOnWrite = true;
        int rcMismatch = PowerManager.BatteryCharge.Program.Execute(
            ["--data-dir", _tempDir, "--reason", "mismatch-test"],
            adapter,
            () => (true, 80),
            () => clock.AddMinutes(1));
        Assert.Equal(2, rcMismatch);
        Assert.Contains("MISMATCH", File.ReadAllText(_paths.EcLogPath));
        Assert.True(File.Exists(_paths.BatteryErrorLogPath));
    }
}
