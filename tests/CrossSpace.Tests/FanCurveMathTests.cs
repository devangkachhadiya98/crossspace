using CrossSpace.Core.Thermal;
using Xunit;

namespace CrossSpace.Tests;

public sealed class FanCurveMathTests
{
    [Theory]
    [InlineData(20.0, 30)]
    [InlineData(40.0, 30)]
    [InlineData(50.0, 40)]
    [InlineData(60.0, 50)]
    [InlineData(90.0, 95)]
    [InlineData(105.0, 95)]
    public void InterpolatesLinearlyAndClampsEndpoints(double tempC, int expectedDuty)
    {
        int[] temps = { 40, 60, 75, 90 };
        int[] duties = { 30, 50, 75, 95 };

        int actual = FanCurveMath.InterpolateDutyPercent(tempC, temps, duties);
        Assert.Equal(expectedDuty, actual);
    }

    [Fact]
    public void ReturnsSafeFallbackWhenCurveArraysAreInvalid()
    {
        Assert.Equal(50, FanCurveMath.InterpolateDutyPercent(65, Array.Empty<int>(), Array.Empty<int>()));
        Assert.Equal(50, FanCurveMath.InterpolateDutyPercent(65, new[] { 40, 60 }, new[] { 30 }));
    }

    [Fact]
    public void ReturnsZeroDbaWhenNoFansSpin()
    {
        var (dba, label) = FanCurveMath.EstimateAcousticDba(0, 0);
        Assert.Equal(0.0, dba);
        Assert.Equal("Zero RPM", label);
    }

    [Fact]
    public void CombinesDualIdenticalFansLogarithmicallyAndIncreasesWithRpm()
    {
        var (singleLow, _) = FanCurveMath.EstimateAcousticDba(1800, 0);
        var (dualSame, _) = FanCurveMath.EstimateAcousticDba(1800, 1800);
        var (dualHigh, labelHigh) = FanCurveMath.EstimateAcousticDba(4800, 4800);

        Assert.InRange(singleLow, 20.5, 21.5);
        Assert.InRange(dualSame - singleLow, 2.8, 3.2); // +3.01 dB for 2 equal incoherent sources
        Assert.True(dualHigh > dualSame);
        Assert.False(string.IsNullOrWhiteSpace(labelHigh));
    }
}
