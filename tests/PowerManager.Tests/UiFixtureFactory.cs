using PowerManager.Core.Logic;
using PowerManager.Core.Models;
using PowerManager.Core.Policy;
using PowerManager.UI;

namespace PowerManager.Tests;

/// <summary>
/// Single source of truth for UI test scenarios: constructs real UiStateView objects
/// directly through PowerPolicy + PowerModeCalculator + UiStateFormatter (zero duplicated JS business copy).
/// </summary>
internal static class UiFixtureFactory
{
    public static IReadOnlyDictionary<string, UiStateView> BuildAllScenarios(DateTimeOffset nowUtc)
    {
        var prefs = new UiPrefs(
            Hours: PowerPolicy.KeepRunningDefaultHours,
            BoostTarget: 95,
            BoostHold: PowerPolicy.BoostHoldMinutesDefault,
            BoostMaxHours: PowerPolicy.BoostMaxHoursDefault,
            RulesExpanded: false);

        return new Dictionary<string, UiStateView>(StringComparer.Ordinal)
        {
            ["normal"] = Build(nowUtc, prefs, keepRunning: false, forcedSleep: false, boostActive: false, slowCharge: false, agentOnline: true),
            ["run"] = Build(nowUtc, prefs, keepRunning: true, forcedSleep: false, boostActive: false, slowCharge: false, agentOnline: true),
            ["boost"] = Build(nowUtc, prefs, keepRunning: false, forcedSleep: false, boostActive: true, slowCharge: false, agentOnline: true),
            ["boost+slow"] = Build(nowUtc, prefs, keepRunning: false, forcedSleep: false, boostActive: true, slowCharge: true, agentOnline: true),
            ["forced"] = Build(nowUtc, prefs, keepRunning: false, forcedSleep: true, boostActive: false, slowCharge: false, agentOnline: true),
            ["run+forced"] = Build(nowUtc, prefs, keepRunning: true, forcedSleep: true, boostActive: false, slowCharge: false, agentOnline: true),
            ["run+forced+boost"] = Build(nowUtc, prefs, keepRunning: true, forcedSleep: true, boostActive: true, slowCharge: false, agentOnline: true),
            ["slow"] = Build(nowUtc, prefs, keepRunning: false, forcedSleep: false, boostActive: false, slowCharge: true, agentOnline: true),
            ["offline"] = Build(nowUtc, prefs, keepRunning: false, forcedSleep: false, boostActive: false, slowCharge: false, agentOnline: false),
        };
    }

    private static UiStateView Build(
        DateTimeOffset nowUtc,
        UiPrefs prefs,
        bool keepRunning,
        bool forcedSleep,
        bool boostActive,
        bool slowCharge,
        bool agentOnline)
    {
        bool acOnline = !forcedSleep;
        int pct = boostActive && slowCharge ? 79 : boostActive ? 88 : slowCharge ? 62 : forcedSleep ? 46 : PowerPolicy.DefaultChargeStopPercent - 1;
        int targetStop = boostActive && slowCharge ? 85 : boostActive ? 95 : PowerPolicy.DefaultChargeStopPercent;
        int targetStart = boostActive ? targetStop - PowerPolicy.BoostHysteresisPercent : PowerPolicy.DefaultChargeStartPercent;
        int chargeMa = slowCharge ? 448 : boostActive ? 2400 : 0;
        int chargeMw = slowCharge ? 5600 : boostActive ? 36500 : 0;
        int dischargeMw = acOnline ? 0 : 11200;
        var updatedUtc = agentOnline ? nowUtc.AddMinutes(-2) : nowUtc.AddMinutes(-45);

        ModeState modeState = keepRunning
            ? ModeState.CreateKeepRunning(nowUtc, durationHours: 4)
            : ModeState.CreateNormal(nowUtc);

        BoostState boostState = boostActive
            ? new BoostState(
                Active: true,
                TargetStart: targetStart,
                TargetStop: targetStop,
                FullHoldMinutes: PowerPolicy.BoostHoldMinutesDefault,
                MaxTotalHours: PowerPolicy.BoostMaxHoursDefault,
                StartedAtUtc: nowUtc.AddMinutes(-15),
                DeadlineUtc: nowUtc.AddHours(PowerPolicy.BoostMaxHoursDefault),
                FullSinceUtc: null,
                ReachedTarget: false,
                UnpluggedSinceUtc: null,
                RevertedAtUtc: null,
                LastReason: null)
            : BoostState.Inactive with
            {
                LastReason = $"Auto-reverted to {PowerPolicy.DefaultChargeStartPercent}-{PowerPolicy.DefaultChargeStopPercent}%: Held >= 95% on AC for {PowerPolicy.BoostHoldMinutesDefault} minutes"
            };

        var win = new WindowsBatteryTelemetry(
            Online: acOnline,
            Charging: boostActive || slowCharge,
            ChargeMw: chargeMw,
            DischargeMw: dischargeMw,
            RemainingMwh: 50000,
            FullMwh: 68000);

        var snapshot = new ChargeStateSnapshot(
            UpdatedAtUtc: updatedUtc,
            Ec: new EcTelemetry(
                HwOk: true,
                HwStart: targetStart,
                HwStop: targetStop,
                ChargeModeRaw: null,
                ResumeFlagRaw: null,
                ChargeMa: chargeMa,
                SystemW: acOnline ? 24 : 11,
                BatteryC: 32.4,
                SensorsC: null,
                HottestC: 62.0),
            OsPower: new OsPowerSnapshot(acOnline, pct),
            Boost: boostState,
            Target: [targetStart, targetStop],
            Win: win,
            RunReason: "fixture");

        var powerModeView = new UiPowerModeView(
            Ac: UiStateFormatter.FormatPowerModeZh(PowerModeCalculator.GetWindowsPowerMode(acOnline: true, pct)),
            Dc: UiStateFormatter.FormatPowerModeZh(PowerModeCalculator.GetWindowsPowerMode(acOnline: false, pct)));

        return new UiStateView(
            Agent: agentOnline,
            DryRun: false,
            ForcedSleep: forcedSleep,
            RulesExpanded: false,
            DataDir: "%LOCALAPPDATA%\\PowerManager",
            Mode: UiStateFormatter.BuildModeView(modeState, prefs.Hours, nowUtc),
            PowerMode: powerModeView,
            Battery: UiStateFormatter.BuildBatteryView(acOnline, pct, snapshot, nowUtc, liveWin: win),
            Boost: UiStateFormatter.BuildBoostView(boostState, nowUtc),
            BoostPrefs: UiStateFormatter.BuildBoostPrefsView(prefs),
            AgentBusy: false);
    }
}
