using System.Text.Json;
using Mindy.Cli;
using Mindy.Tests.Support;
using Xunit;

namespace Mindy.Tests.Cli;

/// <summary>End-to-end one-shot runs against <see cref="LoopbackStation"/> over real loopback TCP (ephemeral ports).</summary>
public class OneShotTests
{
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;
    private static readonly Dictionary<string, string> NoEnvironment = []; // ignore MINDY_* set on the dev machine

    private Task<(int Code, string Out, string Err)> RunAsync(params string[] args) => RunAsync(new CtrlCSignal(), args);

    private async Task<(int Code, string Out, string Err)> RunAsync(CtrlCSignal signal, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await CliApp.RunAsync([.. args, "--no-log-file"], TextReader.Null, stdout, stderr, signal, color: false, NoEnvironment)
            .WaitAsync(TimeSpan.FromSeconds(30), ct);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private static async Task<string[]> DownStationArgsAsync()
    {
        var (c, a, r) = await LoopbackStation.ReservePortsAsync();
        return LoopbackStation.PortArgs(c, a, r);
    }

    [Fact]
    public async Task OneShot_Ping_Exit0()
    {
        await using var station = await LoopbackStation.StartAsync();
        var (code, stdout, _) = await RunAsync(["ping", .. station.Args]);
        Assert.Equal(ExitCodes.Success, code);
        Assert.StartsWith("✔ PONG", stdout);
        Assert.Equal(1, station.CommandsReceived);
    }

    [Fact]
    public async Task OneShot_AllFourMetrics_DecodedWithUnits()
    {
        await using var station = await LoopbackStation.StartAsync();
        foreach (var (name, expected) in new[]
        {
            ("temperature", "✔ OBC temperature: 21.5 °C"), ("battery", "✔ Battery voltage: 3712 mV"),
            ("uptime", "✔ Uptime: 3600 s"), ("resets", "✔ Reset count: 2"),
        })
        {
            var (code, stdout, _) = await RunAsync(["metric", name, .. station.Args]);
            Assert.Equal(ExitCodes.Success, code);
            Assert.StartsWith(expected + Environment.NewLine, stdout);
        }
    }

    [Fact]
    public async Task OneShot_SequentialSessions_OneStation_AllSucceed()
    {
        // Each session's command channel must be paired with its own ack/response sockets, never a previous session's.
        await using var station = await LoopbackStation.StartAsync();
        for (var i = 0; i < 10; i++)
        {
            var (code, stdout, _) = await RunAsync(["ping", "--response-timeout-ms", "2000", .. station.Args]);
            Assert.True(code == ExitCodes.Success, $"session {i}: exit {code}, stdout: {stdout}");
        }
        Assert.Equal(30, station.ConnectionsAccepted);
        Assert.Equal(10, station.CommandsReceived);
    }

    [Fact]
    public async Task OneShot_Json_SingleDocumentOnStdout()
    {
        await using var station = await LoopbackStation.StartAsync();
        var (code, stdout, _) = await RunAsync(["metric", "battery", "--json", .. station.Args]);
        Assert.Equal(ExitCodes.Success, code);
        using var doc = JsonDocument.Parse(stdout); // throws on anything after the first value
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
        Assert.Equal("success", doc.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(3712, doc.RootElement.GetProperty("value").GetDouble());
    }

    [Fact]
    public async Task OneShot_UnknownMetric_Exit2_NoConnection()
    {
        await using var station = await LoopbackStation.StartAsync();
        var (code, stdout, _) = await RunAsync(["metric", "foo", .. station.Args]);
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Equal("✖ Not sent: unknown metric 'foo' (use temperature, battery, uptime, resets)", stdout.TrimEnd());
        Assert.Equal(0, station.ConnectionsAccepted);
    }

    [Fact]
    public async Task OneShot_UnknownMetric_Json_SingleDocument()
    {
        await using var station = await LoopbackStation.StartAsync();
        var (code, stdout, _) = await RunAsync(["metric", "foo", "--json", .. station.Args]);
        Assert.Equal(ExitCodes.Usage, code);
        using var doc = JsonDocument.Parse(stdout);
        Assert.Equal("not_sent", doc.RootElement.GetProperty("outcome").GetString());
        Assert.Equal("metric", doc.RootElement.GetProperty("command").GetString());
        Assert.Equal("foo", doc.RootElement.GetProperty("metric").GetString());
        Assert.Equal(0, station.ConnectionsAccepted);
    }

    [Fact]
    public async Task OneShot_InvalidPort_Exit2_NoConnection()
    {
        await using var station = await LoopbackStation.StartAsync();
        var (code, stdout, stderr) = await RunAsync(["ping", "--json", .. LoopbackStation.PortArgs(station.CommandPort, 0, station.ResponsePort)]);
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("--ack-port must be between 1 and 65535 (got 0)", stderr);
        Assert.Equal("", stdout);
        Assert.Equal(0, station.ConnectionsAccepted);
    }

    [Fact]
    public async Task OneShot_InvalidTimeout_Exit2_MessageUsesFlagAndMilliseconds()
    {
        await using var station = await LoopbackStation.StartAsync();
        var (code, stdout, stderr) = await RunAsync(["ping", "--ack-timeout-ms", "0", .. station.Args]);
        Assert.Equal(ExitCodes.Usage, code);
        Assert.Contains("--ack-timeout-ms must be greater than 0 and at most 10 minutes (got 0 ms)", stderr);
        Assert.Equal("", stdout);
        Assert.Equal(0, station.ConnectionsAccepted);
    }

    [Fact]
    public async Task OneShot_ParseError_Exit2()
    {
        var (code, stdout, stderr) = await RunAsync("metric");
        Assert.Equal(ExitCodes.Usage, code);
        Assert.NotEqual("", stderr);
        Assert.Equal("", stdout);
    }

    [Fact]
    public async Task OneShot_StationDown_Exit3()
    {
        var (code, stdout, _) = await RunAsync(["ping", .. await DownStationArgsAsync()]);
        Assert.Equal(ExitCodes.Connection, code);
        Assert.StartsWith("✖ Connection failed", stdout);
    }

    [Fact]
    public async Task OneShot_Json_ConnectionFailure_EmitsSingleDocument()
    {
        var (code, stdout, _) = await RunAsync(["ping", "--json", .. await DownStationArgsAsync()]);
        Assert.Equal(ExitCodes.Connection, code);
        using var doc = JsonDocument.Parse(stdout);
        Assert.Equal("connection_failed", doc.RootElement.GetProperty("outcome").GetString());
        Assert.True(doc.RootElement.TryGetProperty("channel", out _));
    }

    [Fact]
    public async Task OneShot_DroppedReply_Exit5()
    {
        // Real time: waits the 200 ms response timeout (tolerance: test takes ~0.2 s plus connect).
        await using var station = await LoopbackStation.StartAsync();
        station.DropReplies = true;
        var (code, stdout, _) = await RunAsync(["ping", "--response-timeout-ms", "200", "--ack-timeout-ms", "100", .. station.Args]);
        Assert.Equal(ExitCodes.Unknown, code);
        Assert.StartsWith("? Outcome unknown: no reply within 0.2 s (ACK received)", stdout);
    }

    [Fact]
    public async Task OneShot_Json_DroppedReply_HasNoReplyMs()
    {
        await using var station = await LoopbackStation.StartAsync();
        station.DropReplies = true;
        var (code, stdout, _) = await RunAsync(["ping", "--json", "--response-timeout-ms", "200", "--ack-timeout-ms", "100", .. station.Args]);
        Assert.Equal(ExitCodes.Unknown, code);
        var root = JsonDocument.Parse(stdout).RootElement;
        Assert.Equal("outcome_unknown", root.GetProperty("outcome").GetString());
        Assert.False(root.TryGetProperty("replyMs", out _)); // no reply arrived, so no reply time
        Assert.True(root.TryGetProperty("ackLatencyMs", out _)); // the ACK did arrive
    }

    [Fact]
    public async Task OneShot_SatelliteError_Exit4()
    {
        await using var station = await LoopbackStation.StartAsync();
        station.MetricValues.Remove(0x03);
        var (code, stdout, _) = await RunAsync(["metric", "uptime", .. station.Args]);
        Assert.Equal(ExitCodes.SatelliteError, code);
        Assert.StartsWith("✖ Satellite error: UNKNOWN_METRIC (code 1)", stdout);
    }

    [Fact]
    public async Task OneShot_CtrlCBeforeConnect_NotSentCancelled_Exit130()
    {
        await using var station = await LoopbackStation.StartAsync();
        var signal = new CtrlCSignal();
        signal.Signal();
        var (code, stdout, _) = await RunAsync(signal, ["ping", .. station.Args]);
        Assert.Equal(ExitCodes.Interrupted, code);
        Assert.StartsWith("✖ Not sent: cancelled", stdout);
    }

    [Fact]
    public async Task OneShot_CtrlCAwaitingReply_UnknownCancelled_Exit130()
    {
        await using var station = await LoopbackStation.StartAsync();
        station.DropReplies = true;
        var signal = new CtrlCSignal();
        var run = RunAsync(signal, ["ping", .. station.Args]);
        await LogWait.UntilAsync(() => station.CommandsReceived == 1, "command at the station");
        signal.Signal();
        var (code, stdout, _) = await run;
        Assert.Equal(ExitCodes.Interrupted, code);
        Assert.StartsWith("? Outcome unknown: cancelled before the reply", stdout);
    }

    [Fact]
    public async Task Help_ListsCommandsAndOptions()
    {
        var (code, stdout, _) = await RunAsync("--help");
        Assert.Equal(ExitCodes.Success, code);
        Assert.Contains("ping", stdout);
        Assert.Contains("metric", stdout);
        Assert.Contains("--ack-port", stdout);
    }

    [Fact]
    public void CtrlCSignal_CancelsActiveCommand_ElseShutdown()
    {
        var signal = new CtrlCSignal();
        var command = signal.BeginCommand();
        signal.Signal();
        Assert.True(command.IsCancellationRequested);
        Assert.False(signal.ShutdownToken.IsCancellationRequested);
        signal.EndCommand();
        signal.Signal();
        Assert.True(signal.ShutdownToken.IsCancellationRequested);
        Assert.True(signal.BeginCommand().IsCancellationRequested); // shutting down: a new command starts cancelled
    }
}
