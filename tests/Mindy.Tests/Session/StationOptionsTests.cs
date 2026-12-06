using Xunit;
using Mindy.Core.Session;

namespace Mindy.Tests.Session;

public class StationOptionsTests
{
    [Fact] public void Defaults_AreValid() => Assert.Empty(new StationOptions().Validate());

    [Fact] public void Default_ResponseTimeout_Is5s() => Assert.Equal(TimeSpan.FromSeconds(5), new StationOptions().ResponseTimeout);

    [Fact]
    public void Validate_ReportsEveryBadFieldAtOnce()
    {
        var errors = new StationOptions
        {
            Host = " ", AckPort = 0, ResponsePort = 70000,
            AckTimeout = TimeSpan.Zero, ResponseTimeout = TimeSpan.FromMilliseconds(500),
        }.Validate();
        Assert.Contains(errors, e => e.StartsWith("Host"));
        Assert.Contains("AckPort must be between 1 and 65535 (got 0).", errors);
        Assert.Contains(errors, e => e.StartsWith("ResponsePort"));
        Assert.Contains(errors, e => e.StartsWith("AckTimeout"));
    }

    [Fact]
    public void Validate_ResponseShorterThanAck_Fails() =>
        Assert.Contains(new StationOptions { AckTimeout = TimeSpan.FromSeconds(2), ResponseTimeout = TimeSpan.FromSeconds(1) }.Validate(),
            e => e.StartsWith("ResponseTimeout"));

    [Fact]
    public void Validate_TimeoutOverTenMinutes_Fails() =>
        Assert.Contains(new StationOptions { ConnectTimeout = TimeSpan.FromMinutes(11) }.Validate(),
            e => e.StartsWith("ConnectTimeout"));
}
