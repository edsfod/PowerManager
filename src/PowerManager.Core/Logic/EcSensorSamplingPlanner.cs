namespace PowerManager.Core.Logic;

/// <summary>
/// EC 温度传感器分级/分频采样规划器（纯函数，无 IO 副作用）。
/// - 首次运行（无历史传感器集合）：全量扫描 0..15 自动发现本机有效传感器；
/// - 常规运行（距上次采集超过 60 秒）：仅扫描已发现的有效传感器集合（跳过不存在的空传感器）；
/// - 连续高频刷新（60 秒内）：快路径仅采上次最热的前 2 路传感器，其余慢变板载传感器沿用 60 秒内缓存值。
/// </summary>
public static class EcSensorSamplingPlanner
{
    public static readonly TimeSpan FastPathWindow = TimeSpan.FromSeconds(60);
    public const int FastPathHotSensorCount = 2;

    public static (byte[]? IndicesToProbe, bool IsFastPath) SelectSensorsToProbe(
        IReadOnlyDictionary<string, double>? previousSensors,
        DateTimeOffset? previousUpdatedAtUtc,
        DateTimeOffset nowUtc,
        int maxSensorCount = 16)
    {
        if (previousSensors is not { Count: > 0 })
        {
            return (null, false);
        }

        var valid = new List<(byte Index, double Temp)>(previousSensors.Count);
        foreach (var (key, temp) in previousSensors)
        {
            if (byte.TryParse(key, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out byte idx)
                && idx < maxSensorCount)
            {
                valid.Add((idx, temp));
            }
        }

        if (valid.Count == 0)
        {
            return (null, false);
        }

        if (previousUpdatedAtUtc.HasValue
            && nowUtc >= previousUpdatedAtUtc.Value
            && (nowUtc - previousUpdatedAtUtc.Value) <= FastPathWindow
            && valid.Count > FastPathHotSensorCount)
        {
            byte[] hotIndices = valid
                .OrderByDescending(x => x.Temp)
                .ThenBy(x => x.Index)
                .Take(FastPathHotSensorCount)
                .Select(x => x.Index)
                .OrderBy(x => x)
                .ToArray();
            return (hotIndices, true);
        }

        byte[] allKnown = valid
            .Select(x => x.Index)
            .Distinct()
            .OrderBy(x => x)
            .ToArray();
        return (allKnown, false);
    }

    public static (Dictionary<string, double> Sensors, double? HottestC) MergeSensors(
        IReadOnlyDictionary<string, double>? freshlyRead,
        IReadOnlyDictionary<string, double>? previousSensors,
        bool wasFastPath)
    {
        var merged = new Dictionary<string, double>(StringComparer.Ordinal);
        if (wasFastPath && previousSensors is { Count: > 0 })
        {
            foreach (var (k, v) in previousSensors)
            {
                merged[k] = v;
            }
        }

        if (freshlyRead is { Count: > 0 })
        {
            foreach (var (k, v) in freshlyRead)
            {
                merged[k] = v;
            }
        }

        double? hottest = merged.Count > 0 ? merged.Values.Max() : null;
        return (merged, hottest);
    }
}
