using System.Management;
using PowerManager.Core.Models;

namespace PowerManager.Platform.Win32;

/// <summary>
/// 读取 Windows 标准 root\wmi BatteryStatus 与 BatteryFullChargedCapacity（无需管理员权限，约 46 ms）。
/// 供普通权限的 UI / pmctl 实时获取充放电功率，避免依赖提权任务落盘的 state.json。
/// </summary>
public static class WindowsBatteryWmiReader
{
    private const string WmiNamespace = @"\\.\root\wmi";

    public static WindowsBatteryTelemetry? TryRead()
    {
        try
        {
            return Read();
        }
        catch
        {
            return null;
        }
    }

    public static WindowsBatteryTelemetry? Read()
    {
        var scope = new ManagementScope(WmiNamespace);
        scope.Connect();

        bool online = false;
        bool charging = false;
        int chargeMw = 0;
        int dischargeMw = 0;
        int remainingMwh = 0;
        bool foundBattery = false;

        using (var searcher = new ManagementObjectSearcher(
            scope,
            new ObjectQuery("SELECT PowerOnline, Charging, ChargeRate, DischargeRate, RemainingCapacity FROM BatteryStatus")))
        using (var collection = searcher.Get())
        {
            foreach (ManagementBaseObject obj in collection)
            {
                using (obj)
                {
                    online = Convert.ToBoolean(obj["PowerOnline"]);
                    charging = Convert.ToBoolean(obj["Charging"]);
                    chargeMw = Convert.ToInt32(obj["ChargeRate"]);
                    dischargeMw = Convert.ToInt32(obj["DischargeRate"]);
                    remainingMwh = Convert.ToInt32(obj["RemainingCapacity"]);
                    foundBattery = true;
                    break;
                }
            }
        }

        if (!foundBattery)
        {
            return null;
        }

        int fullMwh = 0;
        using (var searcher = new ManagementObjectSearcher(
            scope,
            new ObjectQuery("SELECT FullChargedCapacity FROM BatteryFullChargedCapacity")))
        using (var collection = searcher.Get())
        {
            foreach (ManagementBaseObject obj in collection)
            {
                using (obj)
                {
                    fullMwh = Convert.ToInt32(obj["FullChargedCapacity"]);
                    break;
                }
            }
        }

        return new WindowsBatteryTelemetry(
            Online: online,
            Charging: charging,
            ChargeMw: chargeMw,
            DischargeMw: dischargeMw,
            RemainingMwh: remainingMwh,
            FullMwh: fullMwh);
    }
}
