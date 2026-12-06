using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Mindy.Cli;
using Mindy.Cli.Rendering;
using Mindy.Core.Session;
using Mindy.Core.Transport;
using Mindy.Tests.Support;
using Xunit;

namespace Mindy.Tests.Cli;

/// <summary>The interactive shell against <see cref="LoopbackStation"/> over real loopback TCP.</summary>
public class InteractiveTests
{
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;
    private readonly StringWriter outText = new(), errText = new();
    private readonly TextWriter stdout, stderr;
    private readonly CtrlCSignal signal = new();
    private readonly FakeLogCollector logs = new();
    private const int CommandWrittenEvent = 10; // SessionLog.CommandWritten: after MarkWritten and the cancel registration

    public InteractiveTests()
    {
        stdout = TextWriter.Synchronized(outText);
        stderr = TextWriter.Synchronized(errText);
    }

    // SyncTextWriter's methods lock on the writer itself; reading under the same lock never races a write.
    private string Out { get { lock (stdout) return outText.ToString(); } }
    private string Err { get { lock (stderr) return errText.ToString(); } }

    private StationSession NewSession(int command, int ack, int response)
    {
        var options = new StationOptions { CommandPort = command, AckPort = ack, ResponsePort = response };
        return new StationSession(options, new TcpStationConnector(options), TimeProvider.System,
            new FakeLogger<StationSession>(logs), IdAllocator.CreateRandom());
    }

    private StationSession NewSession(LoopbackStation s) => NewSession(s.CommandPort, s.AckPort, s.ResponsePort);

    private Task<int> StartShell(StationSession session, TextReader stdin) =>
        new InteractiveShell(session, new HumanRenderer(false, new()), stdin, stdout, stderr, signal).RunAsync()
            .WaitAsync(TimeSpan.FromSeconds(30), ct);

    [Fact]
    public async Task Interactive_PingAndAllMetrics_OneSession()
    {
        await using var station = await LoopbackStation.StartAsync();
        await using var session = NewSession(station);
        var code = await StartShell(session, new StringReader(
            "ping\nmetric temperature\nmetric battery\nmetric uptime\nmetric resets\nstatus\nquit\n"));

        Assert.Equal(0, code);
        foreach (var expected in new[]
        {
            "✔ PONG", "✔ OBC temperature: 21.5 °C", "✔ Battery voltage: 3712 mV", "✔ Uptime: 3600 s", "✔ Reset count: 2",
            "commands 5 (ok 5, satellite error 0, unknown 0)",
        })
            Assert.Contains(expected, Out);
        Assert.Equal(3, station.ConnectionsAccepted);
        Assert.Equal(SessionState.Closed, session.State);
    }

    [Fact]
    public async Task Interactive_ToleratesCaseWhitespaceAndBlankLines()
    {
        await using var station = await LoopbackStation.StartAsync();
        await using var session = NewSession(station);
        var code = await StartShell(session, new StringReader("\n   \nMetric   BATTERY\nmetric\nmetric foo\nfrobnicate\nhelp\nconnect\nquit\n"));

        Assert.Equal(0, code);
        Assert.Contains("✔ Battery voltage: 3712 mV", Out);
        Assert.Contains("usage: metric <temperature|battery|uptime|resets>", Out);
        Assert.Contains("✖ Not sent: unknown metric 'foo' (use temperature, battery, uptime, resets)", Out);
        Assert.Contains("unknown command 'frobnicate' — type 'help'", Out);
        Assert.Contains("already connected", Out);
        Assert.Contains("metric <name>", Out); // help
        Assert.Equal(1, station.CommandsReceived);
    }

    [Fact]
    public async Task Interactive_ShellInput_LogsVerbOnly()
    {
        await using var station = await LoopbackStation.StartAsync();
        await using var session = NewSession(station);
        var shellLogs = new FakeLogCollector();
        var code = await new InteractiveShell(session, new HumanRenderer(false, new()), new StringReader("Metric s3cret-arg\nhunter2 x\nquit\n"),
            stdout, stderr, signal, new FakeLogger(shellLogs)).RunAsync().WaitAsync(TimeSpan.FromSeconds(30), ct);

        Assert.Equal(0, code);
        var inputs = shellLogs.GetSnapshot().Where(r => r.Id.Id == 101).ToList();
        Assert.Equal(["metric", "unknown", "quit"], inputs.Select(r => r.GetStructuredStateValue("Verb")));
        Assert.DoesNotContain(shellLogs.GetSnapshot(), r => r.Message.Contains("s3cret", StringComparison.Ordinal)
                                                           || r.Message.Contains("hunter2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Interactive_StdinEof_StopsCleanly()
    {
        await using var station = await LoopbackStation.StartAsync();
        await using var session = NewSession(station);
        var code = await StartShell(session, new StringReader("ping\n"));

        Assert.Equal(0, code);
        Assert.Contains("✔ PONG", Out);
        Assert.Equal(SessionState.Closed, session.State);
    }

    [Fact]
    public async Task Interactive_StartsWithStationDown_ConnectLaterSucceeds()
    {
        var (c, a, r) = await LoopbackStation.ReservePortsAsync();
        await using var session = NewSession(c, a, r);
        using var stdin = new ScriptedReader();
        var shell = StartShell(session, stdin);

        stdin.Send("status", "ping");
        await LogWait.UntilAsync(() => Out.Contains("✖ Not sent: not connected"), "not connected result");
        await using var station = await LoopbackStation.StartAsync(c, a, r);
        stdin.Send("connect", "ping", "quit");

        Assert.Equal(0, await shell);
        Assert.Contains("✖ Connection failed", Out);
        Assert.Contains("type 'connect' to retry", Out);
        Assert.Contains("not connected — type 'connect'", Out); // status while down
        Assert.Contains("✔ PONG", Out);
        Assert.True(Out.IndexOf("Not sent: not connected", StringComparison.Ordinal) < Out.IndexOf("✔ PONG", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Interactive_SessionLost_NotifiesOnStderr()
    {
        await using var station = await LoopbackStation.StartAsync();
        await using var session = NewSession(station);
        using var stdin = new ScriptedReader();
        var shell = StartShell(session, stdin);

        await LogWait.UntilAsync(() => session.State == SessionState.Ready, "connected session");
        await station.StopAsync();
        await LogWait.UntilAsync(() => Err.Contains("type 'connect'"), "session lost notice");
        stdin.Send("ping", "quit");

        Assert.Equal(0, await shell);
        Assert.Contains("session lost:", Err);
        Assert.Contains("✖ Not sent: not connected", Out);
    }

    [Fact]
    public async Task Interactive_CtrlC_DuringCommand_UnknownCancelled_SessionStaysOpen()
    {
        await using var station = await LoopbackStation.StartAsync();
        station.DropReplies = true;
        await using var session = NewSession(station);
        using var stdin = new ScriptedReader();
        var shell = StartShell(session, stdin);

        stdin.Send("ping");
        // Write fully complete on the client side: a cancel now is "after the write", never "during" it.
        await LogWait.ForEventAsync(logs, CommandWrittenEvent);
        signal.Signal();
        await LogWait.UntilAsync(() => Out.Contains("cancelled before the reply"), "cancelled result");
        station.DropReplies = false;
        stdin.Send("ping", "quit");

        Assert.Equal(0, await shell);
        Assert.Contains("? Outcome unknown: cancelled before the reply", Out);
        Assert.Contains("✔ PONG", Out);
        Assert.Equal(3, station.ConnectionsAccepted);
        Assert.Equal("", Err);
    }

    [Fact]
    public async Task Interactive_CtrlC_DuringWrite_ResultBeforeSessionLostNotice()
    {
        var station = new InMemoryStation { CommandWriteFault = WriteFault.Block };
        var options = new StationOptions();
        await using var session = new StationSession(options, station, TimeProvider.System,
            NullLogger<StationSession>.Instance, IdAllocator.CreateRandom());
        var text = new StringWriter();
        var both = TextWriter.Synchronized(text); // one stream for stdout and stderr, so the order is observable
        using var stdin = new ScriptedReader();
        var shell = new InteractiveShell(session, new HumanRenderer(false, options), stdin, both, both, signal).RunAsync();

        string Read() { lock (both) return text.ToString(); }

        stdin.Send("ping");
        await station.CommandWriteBlocked.WaitAsync(TimeSpan.FromSeconds(5), ct);
        signal.Signal();
        await LogWait.UntilAsync(() => Read().Contains("type 'connect'"), "session lost notice");
        stdin.Send("quit");

        Assert.Equal(0, await shell.WaitAsync(TimeSpan.FromSeconds(30), ct));
        var all = Read();
        var result = all.IndexOf("? Outcome unknown: cancelled before the reply", StringComparison.Ordinal);
        var notice = all.IndexOf("session lost: command channel write cancelled — type 'connect'", StringComparison.Ordinal);
        Assert.True(result >= 0 && notice > result, all);
    }

    [Fact]
    public async Task Interactive_CtrlC_WhenIdle_Exits0()
    {
        await using var station = await LoopbackStation.StartAsync();
        await using var session = NewSession(station);
        using var stdin = new ScriptedReader();
        var shell = StartShell(session, stdin);

        await LogWait.UntilAsync(() => Out.Contains("mindy> "), "prompt");
        signal.Signal();

        Assert.Equal(0, await shell);
        Assert.Equal(SessionState.Closed, session.State);
    }

    [Fact]
    public void Status_Copy()
    {
        var r = new HumanRenderer(false, new());
        var s = new SessionStatsSnapshot("3f2a91c0", new TimeSpan(0, 4, 12), 7, 6, 0, 1, 0, 0, 2, 0, 0, 1,
            TimeSpan.FromMilliseconds(980), TimeSpan.FromMilliseconds(1120), TimeSpan.FromMilliseconds(1310), CorruptFrames: 3, UnsolicitedPackets: 4);
        Assert.Equal(
            "session 3f2a91c0 · up 00:04:12 · commands 7 (ok 6, satellite error 0, unknown 1)\n" +
            "reply min/avg/max 0.98/1.12/1.31 s · ack timeouts 0 · unmatched replies 2 · missed response frames 1\n" +
            "unmatched acks 0 · unattributed errors 0 · invalid packets 0 · unsolicited packets 4 · corrupt frames 3",
            r.RenderStatus(s, SessionState.Ready).ReplaceLineEndings("\n"));
        Assert.StartsWith("reply min/avg/max -/-/- s ·",
            r.RenderStatus(s with { ReplyMin = null, ReplyAvg = null, ReplyMax = null }, SessionState.Ready).ReplaceLineEndings("\n").Split('\n')[1]);
        Assert.Equal("not connected — type 'connect'", r.RenderStatus(s, SessionState.Closed));
    }
}
