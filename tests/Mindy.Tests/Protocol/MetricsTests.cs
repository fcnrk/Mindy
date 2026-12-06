using Xunit;
using Mindy.Core.Protocol;
using static Mindy.Tests.Support.HexUtil;

namespace Mindy.Tests.Protocol;

public class MetricsTests
{
    [Fact]
    public void Decode_FractionalAndNegativeTemperature()
    {
        Assert.Equal(21.5, Metrics.Decode(MetricId.ObcTemperature, Hex("00 00 AC 41")));
        Assert.Equal(-12.25, Metrics.Decode(MetricId.ObcTemperature, Hex("00 00 44 C1")));
    }

    [Fact]
    public void Decode_UnsignedAboveSignedRange()
    {
        Assert.Equal(3_000_000_000d, Metrics.Decode(MetricId.Uptime, Hex("00 5E D0 B2")));
        Assert.Equal(40_000d, Metrics.Decode(MetricId.ResetCount, Hex("40 9C")));
    }

    [Theory]
    [InlineData("battery")]
    [InlineData("BATTERY")]
    [InlineData("2")]
    public void TryParse_AcceptsNameOrId(string text)
    {
        Assert.True(Metrics.TryParse(text, out var m));
        Assert.Equal(MetricId.BatteryVoltage, m.Id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("9")]
    [InlineData("0")]
    [InlineData("voltage")]
    public void TryParse_RejectsUnknown(string text) => Assert.False(Metrics.TryParse(text, out _));

    [Fact]
    public void All_IsOrderedAndTryGetMatches()
    {
        Assert.Equal([1, 2, 3, 4], Metrics.All.Select(m => (int)m.Id));
        Assert.True(Metrics.TryGet(4, out var m));
        Assert.Equal("resets", m.CliName);
        Assert.False(Metrics.TryGet(5, out _));
    }
}
