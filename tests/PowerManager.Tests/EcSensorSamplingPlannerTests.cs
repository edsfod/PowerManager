using PowerManager.Core.Logic;

namespace PowerManager.Tests;

public sealed class EcSensorSamplingPlannerTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);

    private static readonly Dictionary<string, double> SampleSensors = new()
    {
        ["0"] = 68.0,
        ["5"] = 50.2,
        ["7"] = 35.8,
        ["8"] = 42.3,
        ["11"] = 43.1,
        ["14"] = 34.3,
        ["15"] = 29.1
    };

    [Fact]
    public void FirstRunWithoutHistory_ReturnsFullDiscoveryScan()
    {
        var (indices, fast) = EcSensorSamplingPlanner.SelectSensorsToProbe(null, null, BaseUtc);
        Assert.Null(indices);
        Assert.False(fast);
    }

    [Fact]
    public void AfterFastPathWindow_ScansOnlyKnownValidSensors()
    {
        var (indices, fast) = EcSensorSamplingPlanner.SelectSensorsToProbe(
            SampleSensors, BaseUtc, BaseUtc.AddSeconds(65));

        Assert.False(fast);
        Assert.Equal([0, 5, 7, 8, 11, 14, 15], indices);
    }

    [Fact]
    public void WithinFastPathWindow_ProbesTopTwoHottestSensorsOnly()
    {
        var (indices, fast) = EcSensorSamplingPlanner.SelectSensorsToProbe(
            SampleSensors, BaseUtc, BaseUtc.AddSeconds(15));

        Assert.True(fast);
        Assert.Equal([0, 5], indices);
    }

    [Fact]
    public void MergeSensors_FastPathPreservesSlowSensorsAndUpdatesHottest()
    {
        var fresh = new Dictionary<string, double> { ["0"] = 84.0, ["5"] = 51.4 };
        var (merged, hottest) = EcSensorSamplingPlanner.MergeSensors(fresh, SampleSensors, wasFastPath: true);

        Assert.Equal(7, merged.Count);
        Assert.Equal(84.0, merged["0"]);
        Assert.Equal(51.4, merged["5"]);
        Assert.Equal(35.8, merged["7"]);
        Assert.Equal(84.0, hottest);
    }

    [Fact]
    public void MergeSensors_FullPathReplacesPreviousSensors()
    {
        var fresh = new Dictionary<string, double> { ["0"] = 52.0, ["5"] = 48.0 };
        var (merged, hottest) = EcSensorSamplingPlanner.MergeSensors(fresh, SampleSensors, wasFastPath: false);

        Assert.Equal(2, merged.Count);
        Assert.Equal(52.0, hottest);
    }
}
