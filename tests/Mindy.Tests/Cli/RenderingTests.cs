using System.Text.Json;
using Mindy.Cli;
using Mindy.Cli.Rendering;
using Mindy.Core.Protocol;
using Mindy.Core.Session;
using Mindy.Core.Transport;
using Xunit;

namespace Mindy.Tests.Cli;

public class RenderingTests
{
    private static readonly MetricInfo Battery = Metrics.All.Single(m => m.Id == MetricId.BatteryVoltage);

    private static readonly CommandResult SuccessBattery = new(Outcome.Success, new SatelliteCommand.GetMetric(MetricId.BatteryVoltage))
    {
        Sequence = 7, CorrelationId = 9, AckSeen = true,
        AckLatency = TimeSpan.FromMilliseconds(41), ReplyTime = TimeSpan.FromMilliseconds(1190),
        StationRoundTrip = TimeSpan.FromMilliseconds(1020), Metric = new MetricReading(Battery, 3712),
    };

    private static readonly CommandResult TimeoutPing = new(Outcome.OutcomeUnknown, new SatelliteCommand.Ping())
    {
        Sequence = 7, CorrelationId = 9, AckSeen = true, AckLatency = TimeSpan.FromMilliseconds(41),
        UnknownCause = UnknownCause.Timeout, Detail = "no reply within 3 s",
    };

    private static IEnumerable<CommandResult> AllVariants()
    {
        yield return SuccessBattery;
        yield return SuccessBattery with { Metric = null, Command = new SatelliteCommand.Ping(), StationRoundTrip = null, AckLatency = null };
        yield return new CommandResult(Outcome.SatelliteError, new SatelliteCommand.GetMetric(MetricId.Uptime)) { SatelliteErrorCode = 1, ReplyTime = TimeSpan.FromMilliseconds(5) };
        yield return new CommandResult(Outcome.SatelliteError, new SatelliteCommand.GetMetric(MetricId.Uptime)) { SatelliteErrorCode = 9, ReplyTime = TimeSpan.FromMilliseconds(5) };
        yield return new CommandResult(Outcome.NotSent, new SatelliteCommand.Ping()) { NotSentReason = NotSentReason.NotConnected };
        yield return new CommandResult(Outcome.NotSent, new SatelliteCommand.Ping()) { NotSentReason = NotSentReason.Cancelled };
        yield return new CommandResult(Outcome.Busy, new SatelliteCommand.Ping());
        foreach (var cause in Enum.GetValues<UnknownCause>())
            yield return TimeoutPing with { UnknownCause = cause, AckSeen = cause == UnknownCause.Timeout };
    }

    [Fact]
    public void Success_Metric_HumanLines() => Assert.Equal(
        "✔ Battery voltage: 3712 mV\n  ack 41 ms · reply 1.19 s · ground→satellite→ground 1.02 s (station clock)",
        new HumanRenderer(false, new()).Render(SuccessBattery).ReplaceLineEndings("\n"));

    [Fact]
    public void Success_NoAckNoStationClock_TimingLine() => Assert.Equal(
        "✔ PONG\n  ack not seen · reply 1.19 s",
        new HumanRenderer(false, new()).Render(SuccessBattery with
        {
            Command = new SatelliteCommand.Ping(), Metric = null, AckSeen = false, AckLatency = null, StationRoundTrip = null,
        }).ReplaceLineEndings("\n"));

    [Fact]
    public void Temperature_And_ResetCount_Format()
    {
        var r = new HumanRenderer(false, new());
        var temp = Metrics.All.Single(m => m.Id == MetricId.ObcTemperature);
        var resets = Metrics.All.Single(m => m.Id == MetricId.ResetCount);
        Assert.StartsWith("✔ OBC temperature: 21.5 °C\n", r.Render(SuccessBattery with { Metric = new MetricReading(temp, 21.5) }).ReplaceLineEndings("\n"));
        Assert.StartsWith("✔ Reset count: 2\n", r.Render(SuccessBattery with { Metric = new MetricReading(resets, 2) }).ReplaceLineEndings("\n"));
    }

    [Fact]
    public void SatelliteError_KnownAndUnrecognised()
    {
        var r = new HumanRenderer(false, new());
        var err = new CommandResult(Outcome.SatelliteError, new SatelliteCommand.GetMetric(MetricId.Uptime)) { SatelliteErrorCode = 1 };
        Assert.StartsWith("✖ Satellite error: UNKNOWN_METRIC (code 1)", r.Render(err));
        Assert.StartsWith("✖ Satellite error: unrecognised error (code 9)", r.Render(err with { SatelliteErrorCode = 9 }));
    }

    [Fact]
    public void NotSent_Lines()
    {
        var r = new HumanRenderer(false, new());
        var ping = new SatelliteCommand.Ping();
        Assert.Equal("✖ Not sent: not connected", r.Render(new CommandResult(Outcome.NotSent, ping) { NotSentReason = NotSentReason.NotConnected }));
        Assert.Equal("✖ Not sent: cancelled", r.Render(new CommandResult(Outcome.NotSent, ping) { NotSentReason = NotSentReason.Cancelled }));
        Assert.Equal("✖ Not sent: unknown metric '9' (use temperature, battery, uptime, resets)",
            r.Render(new CommandResult(Outcome.NotSent, ping)
            {
                NotSentReason = NotSentReason.InvalidCommand, Detail = "unknown metric '9' (use temperature, battery, uptime, resets)",
            }));
    }

    [Fact]
    public void ConnectFailure_NamesChannelEndpointAndReason() => Assert.Equal(
        "✖ Connection failed: ack channel 127.0.0.1:5002 — connection refused",
        new HumanRenderer(false, new()).RenderConnectFailure(new StationConnectException(ChannelRole.Ack, "connection refused", null)));

    [Fact]
    public void Unknown_Timeout_WarnsReadOnly()
    {
        // Explicit timeout: the copy names the configured value, not whatever the default is today.
        var text = new HumanRenderer(false, new() { ResponseTimeout = TimeSpan.FromSeconds(3) }).Render(TimeoutPing).ReplaceLineEndings("\n");
        Assert.Contains("? Outcome unknown: no reply within 3 s (ACK received)", text);
        Assert.Contains("PING is read-only; sending it again is safe.", text);
    }

    [Fact]
    public void Unknown_OtherCauses_NoAck_MetricHint()
    {
        var r = new HumanRenderer(false, new());
        var metric = TimeoutPing with { Command = new SatelliteCommand.GetMetric(MetricId.Uptime), AckSeen = false, Detail = null };
        Assert.StartsWith("? Outcome unknown: write to the command channel failed (no ACK)", r.Render(metric with { UnknownCause = UnknownCause.WriteFailed }));
        Assert.StartsWith("? Outcome unknown: session lost before the reply (no ACK)", r.Render(metric with { UnknownCause = UnknownCause.SessionLost }));
        Assert.StartsWith("? Outcome unknown: cancelled before the reply (no ACK)", r.Render(metric with { UnknownCause = UnknownCause.Cancelled }));
        Assert.Contains("GET_METRIC is read-only; sending it again is safe.", r.Render(metric));
    }

    [Fact]
    public void Unknown_ShowsTheKnownCause()
    {
        var r = new HumanRenderer(false, new());
        var ping = TimeoutPing with { AckSeen = false };
        Assert.StartsWith("? Outcome unknown: write to the command channel failed: write timed out (no ACK)",
            r.Render(ping with { UnknownCause = UnknownCause.WriteFailed, Detail = "write timed out" }));
        Assert.StartsWith("? Outcome unknown: session lost before the reply: response channel protocol error: BadMagic (no ACK)",
            r.Render(ping with { UnknownCause = UnknownCause.SessionLost, Detail = "response channel protocol error: BadMagic" }));
        // The timeout line already says everything; its detail is not repeated.
        Assert.StartsWith("? Outcome unknown: no reply within 5 s (no ACK)", r.Render(ping));
    }

    [Fact]
    public void NoColor_HasNoEscapeSequences()
    {
        var plain = new HumanRenderer(false, new());
        var colored = new HumanRenderer(true, new());
        var connect = new StationConnectException(ChannelRole.Ack, "connection refused", null);
        foreach (var r in AllVariants())
        {
            Assert.DoesNotContain('\u001b', plain.Render(r));
            Assert.Contains('\u001b', colored.Render(r));
        }
        Assert.DoesNotContain('\u001b', plain.RenderConnectFailure(connect));
        Assert.Contains('\u001b', colored.RenderConnectFailure(connect));
    }

    [Fact]
    public void Json_Success_Shape()
    {
        using var doc = JsonDocument.Parse(JsonRenderer.Render(SuccessBattery));
        var root = doc.RootElement;
        Assert.Equal("success", root.GetProperty("outcome").GetString());
        Assert.Equal("metric", root.GetProperty("command").GetString());
        Assert.Equal("battery", root.GetProperty("metric").GetString());
        Assert.Equal(7u, root.GetProperty("sequence").GetUInt32());
        Assert.Equal(9u, root.GetProperty("correlationId").GetUInt32());
        Assert.True(root.GetProperty("ackSeen").GetBoolean());
        Assert.Equal(41, root.GetProperty("ackLatencyMs").GetDouble());
        Assert.Equal(1190, root.GetProperty("replyMs").GetDouble());
        Assert.Equal(1020, root.GetProperty("stationRoundTripMs").GetDouble());
        Assert.Equal(3712, root.GetProperty("value").GetDouble());
        Assert.Equal("mV", root.GetProperty("unit").GetString());
        Assert.False(root.TryGetProperty("cause", out _));
        Assert.False(root.TryGetProperty("satelliteError", out _));
    }

    [Fact]
    public void Json_Enums_SnakeCase_And_SatelliteError()
    {
        using var unknown = JsonDocument.Parse(JsonRenderer.Render(TimeoutPing with { UnknownCause = UnknownCause.WriteFailed }));
        Assert.Equal("outcome_unknown", unknown.RootElement.GetProperty("outcome").GetString());
        Assert.Equal("write_failed", unknown.RootElement.GetProperty("cause").GetString());
        Assert.Equal("ping", unknown.RootElement.GetProperty("command").GetString());

        using var notSent = JsonDocument.Parse(JsonRenderer.Render(
            new CommandResult(Outcome.NotSent, new SatelliteCommand.GetMetric(default)) { NotSentReason = NotSentReason.InvalidCommand }, "foo"));
        Assert.Equal("not_sent", notSent.RootElement.GetProperty("outcome").GetString());
        Assert.Equal("invalid_command", notSent.RootElement.GetProperty("reason").GetString());
        Assert.Equal("foo", notSent.RootElement.GetProperty("metric").GetString());

        using var err = JsonDocument.Parse(JsonRenderer.Render(
            new CommandResult(Outcome.SatelliteError, new SatelliteCommand.GetMetric(MetricId.Uptime)) { SatelliteErrorCode = 1 }));
        Assert.Equal("satellite_error", err.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(1, err.RootElement.GetProperty("satelliteError").GetProperty("code").GetInt32());
        Assert.Equal("UNKNOWN_METRIC", err.RootElement.GetProperty("satelliteError").GetProperty("name").GetString());
    }

    [Fact]
    public void Json_Float32Value_RoundedLikeHumanOutput()
    {
        var temp = Metrics.All.Single(m => m.Id == MetricId.ObcTemperature);
        var json = JsonRenderer.Render(SuccessBattery with { Metric = new MetricReading(temp, 21.3f) }); // 21.299999237060547 as double
        Assert.Contains("\"value\":21.3,", json);
        Assert.Contains("\"value\":3712,", JsonRenderer.Render(SuccessBattery));
    }

    [Fact]
    public void Json_And_Human_RoundMidpointTheSame()
    {
        var temp = Metrics.All.Single(m => m.Id == MetricId.ObcTemperature);
        var result = SuccessBattery with { Metric = new MetricReading(temp, 21.125f) };
        Assert.Contains("\"value\":21.13,", JsonRenderer.Render(result));
        Assert.Contains("21.13", new HumanRenderer(false, new()).Render(result));
    }

    [Fact]
    public void Json_UnknownMetricDetail_KeepsApostropheLiteral()
    {
        var json = JsonRenderer.Render(new CommandResult(Outcome.NotSent, new SatelliteCommand.Ping())
        {
            NotSentReason = NotSentReason.InvalidCommand, Detail = "unknown metric 'foo' at 5°",
        });
        Assert.Contains("unknown metric 'foo' at 5°", json);
    }

    [Fact]
    public void Json_ConnectFailure_Shape()
    {
        using var doc = JsonDocument.Parse(JsonRenderer.RenderConnectFailure(new StationConnectException(ChannelRole.Ack, "connection refused", null)));
        Assert.Equal("connection_failed", doc.RootElement.GetProperty("outcome").GetString());
        Assert.Equal("ack", doc.RootElement.GetProperty("channel").GetString());
        Assert.Equal("connection refused", doc.RootElement.GetProperty("detail").GetString());
    }
}
