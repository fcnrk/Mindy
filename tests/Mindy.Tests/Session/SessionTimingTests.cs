using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Time.Testing;
using Mindy.Core.Protocol;
using Mindy.Core.Session;
using Mindy.Core.Transport;
using Mindy.Tests.Support;
using Xunit;

namespace Mindy.Tests.Session;

/// <summary>Deadlines (ACK 1 s, response <see cref="Reply"/>, write 1 s by default), write faults and caller cancellation.</summary>
public sealed class SessionTimingTests : IAsyncDisposable
{
    private static readonly TimeSpan Reply = new StationOptions().ResponseTimeout; // the default lives in one place
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;
    private readonly InMemoryStation station = new();
    private readonly FakeTimeProvider time = new();
    private readonly FakeLogCollector logs = new();
    private readonly StationSession session;
    private int written; // CommandWritten events seen so far

    public SessionTimingTests() =>
        session = new StationSession(new StationOptions(), station, time, new FakeLogger<StationSession>(logs), new IdAllocator(100, 500));

    public ValueTask DisposeAsync() => session.DisposeAsync();

    /// <summary>Reads the command frame and waits until the session has marked it written (event 10): deadlines are armed.</summary>
    private async Task<(uint Sequence, uint CorrelationId, byte Type, byte? MetricId)> CommandAsync()
    {
        var cmd = await station.ReadCommandAsync();
        await LogWait.ForEventAsync(logs, 10, ++written);
        return cmd;
    }

    private static Task<CommandResult> Done(Task<CommandResult> send) => send.WaitAsync(TimeSpan.FromSeconds(5));

    private async Task ConnectedAsync() => Assert.True(await session.ConnectAsync(ct));

    [Fact]
    public async Task AckTimeout_RecordsButKeepsWaiting_ThenSuccess()
    {
        await ConnectedAsync();
        var send = session.SendAsync(new SatelliteCommand.Ping(), ct);
        var cmd = await CommandAsync();
        time.Advance(TimeSpan.FromMilliseconds(1_001));
        await LogWait.ForEventAsync(logs, 12);
        Assert.False(send.IsCompleted);
        await station.SendResponseAsync(TestPackets.Pong(cmd.CorrelationId), 1);
        var r = await Done(send);
        Assert.Equal(Outcome.Success, r.Outcome);
        Assert.True(r.AckTimedOut);
        Assert.False(r.AckSeen);
        Assert.Equal(1, session.GetStats().AckTimeouts);
    }

    [Fact]
    public async Task ResponseTimeout_WithAck_OutcomeUnknown()
    {
        await ConnectedAsync();
        var send = session.SendAsync(new SatelliteCommand.Ping(), ct);
        var cmd = await CommandAsync();
        await station.SendAckAsync(cmd.Sequence);
        await LogWait.ForEventAsync(logs, 11);
        time.Advance(Reply);
        var r = await Done(send);
        Assert.Equal((Outcome.OutcomeUnknown, UnknownCause.Timeout), (r.Outcome, r.UnknownCause));
        Assert.True(r.AckSeen);
        Assert.False(r.AckTimedOut);
        await LogWait.ForEventAsync(logs, 14);
        Assert.DoesNotContain(logs.GetSnapshot(), l => l.Id.Id == 12);
        Assert.Equal(SessionState.Ready, session.State);
        var s = session.GetStats();
        Assert.Equal((1, 1, 0), (s.Commands, s.Unknown, s.AckTimeouts));
    }

    [Fact]
    public async Task ResponseTimeout_WithoutAck_OutcomeUnknown_AckNotSeen()
    {
        await ConnectedAsync();
        var send = session.SendAsync(new SatelliteCommand.Ping(), ct);
        await CommandAsync();
        time.Advance(Reply);
        var r = await Done(send);
        Assert.Equal((Outcome.OutcomeUnknown, UnknownCause.Timeout), (r.Outcome, r.UnknownCause));
        Assert.False(r.AckSeen);
        Assert.True(r.AckTimedOut);
        Assert.Equal(SessionState.Ready, session.State);
    }

    [Fact]
    public async Task ResponseTimeout_NotEarly()
    {
        await ConnectedAsync();
        var send = session.SendAsync(new SatelliteCommand.Ping(), ct);
        await CommandAsync();
        time.Advance(Reply - TimeSpan.FromMilliseconds(1));
        Assert.DoesNotContain(logs.GetSnapshot(), l => l.Id.Id == 14); // logged synchronously by the deadline
        Assert.False(send.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(1));
        var r = await Done(send);
        Assert.Equal(UnknownCause.Timeout, r.UnknownCause);
        Assert.Null(r.ReplyTime); // no reply arrived, so there is no reply time
    }

    [Fact]
    public async Task LateReplyAfterTimeout_CountedNotApplied()
    {
        await ConnectedAsync();
        var sendA = session.SendAsync(new SatelliteCommand.Ping(), ct);
        var a = await CommandAsync();
        time.Advance(Reply);
        Assert.Equal(UnknownCause.Timeout, (await Done(sendA)).UnknownCause);
        await station.SendResponseAsync(TestPackets.Pong(a.CorrelationId), 1);
        await LogWait.ForEventAsync(logs, 25);

        var sendB = session.SendAsync(new SatelliteCommand.Ping(), ct);
        var b = await CommandAsync();
        await station.SendResponseAsync(TestPackets.Pong(b.CorrelationId), 2);
        var r = await Done(sendB);
        Assert.Equal(Outcome.Success, r.Outcome);
        Assert.Equal(b.CorrelationId, r.CorrelationId);
        var s = session.GetStats();
        Assert.Equal((2, 1, 1, 0), (s.Commands, s.Ok, s.Unknown, s.UnmatchedReplies));
    }

    [Fact]
    public async Task FragmentedInput_DoesNotExtendDeadline()
    {
        await ConnectedAsync();
        var send = session.SendAsync(new SatelliteCommand.Ping(), ct);
        await CommandAsync();
        var frame = StationFrameCodec.Encode(1, 2_000, TestPackets.Pong(12345));
        await station.SendRawAsync(ChannelRole.Response, frame[..(frame.Length / 2)]);
        time.Advance(Reply);
        var r = await Done(send);
        Assert.Equal((Outcome.OutcomeUnknown, UnknownCause.Timeout), (r.Outcome, r.UnknownCause));
    }

    [Fact]
    public async Task PartialWriteFailure_OutcomeUnknown_SessionClosed()
    {
        await ConnectedAsync();
        station.CommandWriteFault = WriteFault.FailAfterPartial;
        var r = await Done(session.SendAsync(new SatelliteCommand.Ping(), ct));
        Assert.Equal((Outcome.OutcomeUnknown, UnknownCause.WriteFailed), (r.Outcome, r.UnknownCause));
        Assert.Equal(SessionState.Closed, session.State);
        await LogWait.ForEventAsync(logs, 4); // SessionLost on the command channel
        Assert.Equal(1, session.GetStats().Unknown);
    }

    [Fact]
    public async Task BlockedWrite_TimesOut_OutcomeUnknown_SessionClosed()
    {
        await ConnectedAsync();
        station.CommandWriteFault = WriteFault.Block;
        var send = session.SendAsync(new SatelliteCommand.Ping(), ct);
        await station.CommandWriteBlocked;
        time.Advance(TimeSpan.FromSeconds(1));
        var r = await Done(send);
        Assert.Equal((Outcome.OutcomeUnknown, UnknownCause.WriteFailed), (r.Outcome, r.UnknownCause));
        Assert.Equal("write timed out", r.Detail);
        Assert.Equal(SessionState.Closed, session.State);
    }

    [Fact]
    public async Task CancelBeforeSend_NotSent()
    {
        await ConnectedAsync();
        var r = await Done(session.SendAsync(new SatelliteCommand.Ping(), new CancellationToken(true)));
        Assert.Equal((Outcome.NotSent, NotSentReason.Cancelled), (r.Outcome, r.NotSentReason));
        Assert.Equal(SessionState.Ready, session.State);
        await session.StopAsync();
        await Assert.ThrowsAsync<EndOfStreamException>(() => station.ReadCommandAsync()); // no frame reached the station
    }

    [Fact]
    public async Task CancelDuringWrite_OutcomeUnknown_SessionClosed()
    {
        await ConnectedAsync();
        station.CommandWriteFault = WriteFault.Block;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var send = session.SendAsync(new SatelliteCommand.Ping(), cts.Token);
        await station.CommandWriteBlocked;
        await cts.CancelAsync();
        var r = await Done(send);
        Assert.Equal((Outcome.OutcomeUnknown, UnknownCause.Cancelled), (r.Outcome, r.UnknownCause));
        Assert.Equal(SessionState.Closed, session.State);
    }

    [Fact]
    public async Task CancelAfterWrite_OutcomeUnknown_SessionStaysOpen()
    {
        await ConnectedAsync();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sendA = session.SendAsync(new SatelliteCommand.Ping(), cts.Token);
        var a = await CommandAsync();
        await cts.CancelAsync();
        var r = await Done(sendA);
        Assert.Equal((Outcome.OutcomeUnknown, UnknownCause.Cancelled), (r.Outcome, r.UnknownCause));
        Assert.Null(r.ReplyTime);
        Assert.Equal(SessionState.Ready, session.State);

        var sendB = session.SendAsync(new SatelliteCommand.Ping(), ct);
        var b = await CommandAsync();
        await station.SendResponseAsync(TestPackets.Pong(a.CorrelationId), 1); // late: not applied to B
        await LogWait.ForEventAsync(logs, 25);
        Assert.False(sendB.IsCompleted);
        await station.SendResponseAsync(TestPackets.Pong(b.CorrelationId), 2);
        Assert.Equal(Outcome.Success, (await Done(sendB)).Outcome);
        Assert.Equal(0, session.GetStats().UnmatchedReplies);
    }
}
