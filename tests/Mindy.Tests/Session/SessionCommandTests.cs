using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Time.Testing;
using Mindy.Core.Protocol;
using Mindy.Core.Session;
using Mindy.Core.Transport;
using Mindy.Tests.Support;
using Xunit;

namespace Mindy.Tests.Session;

public sealed class SessionCommandTests : IAsyncDisposable
{
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;
    private readonly InMemoryStation station = new();
    private readonly FakeTimeProvider time = new();
    private readonly FakeLogCollector logs = new();
    private readonly StationSession session;
    private int written; // CommandWritten events seen so far

    public SessionCommandTests() =>
        session = new StationSession(new StationOptions(), station, time, new FakeLogger<StationSession>(logs), new IdAllocator(100, 500));

    public ValueTask DisposeAsync() => session.DisposeAsync();

    private async Task ConnectedAsync() => Assert.True(await session.ConnectAsync(ct));

    /// <summary>Reads the command frame and waits until the session has marked it written (event 10).</summary>
    private async Task<(uint Sequence, uint CorrelationId, byte Type, byte? MetricId)> CommandAsync()
    {
        var cmd = await station.ReadCommandAsync();
        await LogWait.ForEventAsync(logs, 10, ++written);
        return cmd;
    }

    private static Task<CommandResult> Done(Task<CommandResult> send) => send.WaitAsync(TimeSpan.FromSeconds(5));

    [Fact]
    public async Task Ping_AckThenPong_Success()
    {
        await ConnectedAsync();
        var send = session.SendAsync(new SatelliteCommand.Ping(), ct);
        var cmd = await CommandAsync();
        Assert.Equal((100u, 500u, (byte)0x01), (cmd.Sequence, cmd.CorrelationId, cmd.Type));
        await station.SendAckAsync(cmd.Sequence, stationMs: 1_000);
        await LogWait.ForEventAsync(logs, 11);
        await station.SendResponseAsync(TestPackets.Pong(cmd.CorrelationId), responseSequence: 1, stationMs: 1_850);
        var r = await Done(send);
        Assert.Equal(Outcome.Success, r.Outcome);
        Assert.True(r.AckSeen);
        Assert.Equal(TimeSpan.FromMilliseconds(850), r.StationRoundTrip);
        Assert.Equal((100u, 500u), (r.Sequence, r.CorrelationId));
        Assert.Equal(TimeSpan.Zero, r.AckLatency);
        Assert.Equal(TimeSpan.Zero, r.ReplyTime);
        var s = session.GetStats();
        Assert.Equal((1, 1), (s.Commands, s.Ok));
        Assert.Single(logs.GetSnapshot(), l => l.Id.Id == 13);
    }

    [Fact]
    public async Task Metric_ReplyBeforeAck_Success_AckNotSeen()
    {
        await ConnectedAsync();
        var send = session.SendAsync(new SatelliteCommand.GetMetric(MetricId.BatteryVoltage), ct);
        var cmd = await CommandAsync();
        Assert.Equal((byte)0x02, cmd.Type);
        Assert.Equal((byte)0x02, cmd.MetricId);
        time.Advance(TimeSpan.FromMilliseconds(1_200));
        await station.SendResponseAsync(TestPackets.Metric(cmd.CorrelationId, 0x02, [0x80, 0x0E]), responseSequence: 1);
        var r = await Done(send);
        Assert.Equal(Outcome.Success, r.Outcome);
        Assert.False(r.AckSeen);
        Assert.Null(r.AckLatency);
        Assert.Null(r.StationRoundTrip);
        Assert.Equal(TimeSpan.FromMilliseconds(1_200), r.ReplyTime);
        Assert.Equal(3712, r.Metric!.Value);
        Assert.Equal("mV", r.Metric.Info.Unit);
    }

    [Fact]
    public async Task AckAlone_NeverSucceeds()
    {
        await ConnectedAsync();
        var send = session.SendAsync(new SatelliteCommand.Ping(), ct);
        var cmd = await CommandAsync();
        time.Advance(TimeSpan.FromMilliseconds(40));
        await station.SendAckAsync(cmd.Sequence);
        await LogWait.ForEventAsync(logs, 11);
        Assert.False(send.IsCompleted);
        await session.StopAsync();
        var r = await Done(send);
        Assert.Equal(Outcome.OutcomeUnknown, r.Outcome);
        Assert.Equal(UnknownCause.SessionLost, r.UnknownCause);
        Assert.Equal("stopped", r.Detail);
        Assert.True(r.AckSeen);
        Assert.Equal(TimeSpan.FromMilliseconds(40), r.AckLatency);
    }

    [Fact]
    public async Task MatchingError_IsSatelliteError()
    {
        await ConnectedAsync();
        var send = session.SendAsync(new SatelliteCommand.GetMetric(MetricId.Uptime), ct);
        var cmd = await CommandAsync();
        await station.SendResponseAsync(TestPackets.Error(cmd.CorrelationId, 1), responseSequence: 1);
        var r = await Done(send);
        Assert.Equal(Outcome.SatelliteError, r.Outcome);
        Assert.Equal((byte)1, r.SatelliteErrorCode);
        Assert.Equal(1, session.GetStats().SatelliteErrors);
    }

    [Fact]
    public async Task UnattributedError_DoesNotComplete()
    {
        await ConnectedAsync();
        var send = session.SendAsync(new SatelliteCommand.Ping(), ct);
        var cmd = await CommandAsync();
        await station.SendResponseAsync(TestPackets.Error(0, 2), responseSequence: 1);
        await LogWait.ForEventAsync(logs, 22);
        Assert.False(send.IsCompleted);
        await station.SendResponseAsync(TestPackets.Pong(cmd.CorrelationId), responseSequence: 2);
        Assert.Equal(Outcome.Success, (await Done(send)).Outcome);
        Assert.Equal(1, session.GetStats().UnattributedErrors);
    }

    [Fact]
    public async Task WrongMetricId_DoesNotComplete()
    {
        await ConnectedAsync();
        var send = session.SendAsync(new SatelliteCommand.GetMetric(MetricId.BatteryVoltage), ct);
        var cmd = await CommandAsync();
        await station.SendResponseAsync(TestPackets.Metric(cmd.CorrelationId, 0x03, [1, 0, 0, 0]), responseSequence: 1);
        await LogWait.ForEventAsync(logs, 21);
        Assert.False(send.IsCompleted);
        await station.SendResponseAsync(TestPackets.Metric(cmd.CorrelationId, 0x02, [0x80, 0x0E]), responseSequence: 2);
        Assert.Equal(Outcome.Success, (await Done(send)).Outcome);
        Assert.Equal(1, session.GetStats().UnmatchedReplies);
    }

    [Fact]
    public async Task InvalidInnerPacket_SkippedSessionContinues()
    {
        await ConnectedAsync();
        var send = session.SendAsync(new SatelliteCommand.Ping(), ct);
        var cmd = await CommandAsync();
        var bad = TestPackets.Pong(cmd.CorrelationId);
        bad[^1] ^= 0xFF;
        await station.SendResponseAsync(bad, responseSequence: 1);
        await LogWait.ForEventAsync(logs, 23);
        Assert.False(send.IsCompleted);
        await station.SendResponseAsync(TestPackets.Pong(cmd.CorrelationId), responseSequence: 2);
        Assert.Equal(Outcome.Success, (await Done(send)).Outcome);
        Assert.Equal(1, session.GetStats().InvalidPackets);
        Assert.Equal(SessionState.Ready, session.State);
    }

    [Fact]
    public async Task StaleReplyFromPreviousCommand_DoesNotCompleteNext()
    {
        await ConnectedAsync();
        var sendA = session.SendAsync(new SatelliteCommand.Ping(), ct);
        var a = await CommandAsync();
        await station.SendResponseAsync(TestPackets.Pong(a.CorrelationId), responseSequence: 1);
        Assert.Equal(Outcome.Success, (await Done(sendA)).Outcome);

        var sendB = session.SendAsync(new SatelliteCommand.Ping(), ct);
        var b = await CommandAsync();
        await station.SendResponseAsync(TestPackets.Pong(a.CorrelationId), responseSequence: 2);
        await LogWait.ForEventAsync(logs, 25);
        Assert.False(sendB.IsCompleted);
        await station.SendResponseAsync(TestPackets.Pong(b.CorrelationId), responseSequence: 3);
        var r = await Done(sendB);
        Assert.Equal(Outcome.Success, r.Outcome);
        Assert.Equal(b.CorrelationId, r.CorrelationId);
        Assert.Equal(0, session.GetStats().UnmatchedReplies);
    }

    [Fact]
    public async Task MismatchedAck_Ignored_Counted()
    {
        await ConnectedAsync();
        var send = session.SendAsync(new SatelliteCommand.Ping(), ct);
        var cmd = await CommandAsync();
        await station.SendAckAsync(cmd.Sequence + 7);
        await LogWait.ForEventAsync(logs, 20);
        await station.SendResponseAsync(TestPackets.Pong(cmd.CorrelationId), responseSequence: 1);
        var r = await Done(send);
        Assert.False(r.AckSeen);
        Assert.Equal(1, session.GetStats().UnmatchedAcks);
    }

    [Fact]
    public async Task SecondSend_WhilePending_IsBusy_WritesNothing()
    {
        await ConnectedAsync();
        var send = session.SendAsync(new SatelliteCommand.Ping(), ct);
        var cmd = await CommandAsync();
        var busy = await Done(session.SendAsync(new SatelliteCommand.GetMetric(MetricId.Uptime), ct));
        Assert.Equal(Outcome.Busy, busy.Outcome);
        await station.SendResponseAsync(TestPackets.Pong(cmd.CorrelationId), responseSequence: 1);
        Assert.Equal(Outcome.Success, (await Done(send)).Outcome);
        await session.StopAsync();
        await Assert.ThrowsAsync<EndOfStreamException>(() => station.ReadCommandAsync()); // nothing after the first frame
        Assert.Equal(1, session.GetStats().Commands);
    }

    [Fact]
    public async Task Send_WhenDisconnected_NotSent()
    {
        var r = await Done(session.SendAsync(new SatelliteCommand.Ping(), ct));
        Assert.Equal(Outcome.NotSent, r.Outcome);
        Assert.Equal(NotSentReason.NotConnected, r.NotSentReason);
        Assert.Single(logs.GetSnapshot(), l => l.Id.Id == 38); // SendRejected
        await ConnectedAsync();
        _ = session.SendAsync(new SatelliteCommand.Ping(), ct);
        Assert.Equal(100u, (await CommandAsync()).Sequence);
    }

    [Fact]
    public async Task Send_UndefinedMetric_NotSentInvalid()
    {
        await ConnectedAsync();
        var r = await Done(session.SendAsync(new SatelliteCommand.GetMetric((MetricId)9), ct));
        Assert.Equal(NotSentReason.InvalidCommand, r.NotSentReason);
    }

    [Fact]
    public async Task Send_CancelledBeforeWrite_NotSentCancelled()
    {
        await ConnectedAsync();
        var r = await Done(session.SendAsync(new SatelliteCommand.Ping(), new CancellationToken(true)));
        Assert.Equal(NotSentReason.Cancelled, r.NotSentReason);
        Assert.Equal(0, session.GetStats().Commands);
    }

    [Fact]
    public async Task ResponseSequenceGap_CountsMissedFrames()
    {
        await ConnectedAsync();
        await station.SendResponseAsync(TestPackets.Pong(7), responseSequence: 1);
        await station.SendResponseAsync(TestPackets.Pong(7), responseSequence: 4);
        await LogWait.ForEventAsync(logs, 24);
        Assert.Equal(2, session.GetStats().MissedResponseFrames);
    }

    [Fact]
    public async Task SessionLostWhilePending_OutcomeUnknown_Once()
    {
        await ConnectedAsync();
        var send = session.SendAsync(new SatelliteCommand.Ping(), ct);
        await CommandAsync();
        station.Close(ChannelRole.Response);
        var r = await Done(send);
        Assert.Equal(Outcome.OutcomeUnknown, r.Outcome);
        Assert.Equal(UnknownCause.SessionLost, r.UnknownCause);
        Assert.Null(r.ReplyTime);
        Assert.Equal("response channel closed by peer", r.Detail); // the channel is named for the operator
        var s = session.GetStats();
        Assert.Equal((1, 1), (s.Commands, s.Unknown));
        Assert.Single(logs.GetSnapshot(), l => l.Id.Id == 13);
    }

    [Fact]
    public async Task Completion_RacesResolveExactlyOnce()
    {
        const int iterations = 200;
        for (var i = 0; i < iterations; i++)
        {
            await ConnectedAsync(); // StopAsync below always closes the session
            var before = session.GetStats().Commands;
            var send = session.SendAsync(new SatelliteCommand.Ping(), ct);
            var cmd = await CommandAsync();
            await Task.WhenAll(
                Task.Run(() => station.SendResponseAsync(TestPackets.Pong(cmd.CorrelationId), responseSequence: 1), ct),
                Task.Run(async () =>
                {
                    Thread.SpinWait(i % 40 * 25); // jitter (CPU only, no sleep) so either side can win
                    await session.StopAsync();
                }, ct));
            var r = await Done(send);
            Assert.True(r.Outcome is Outcome.Success or Outcome.OutcomeUnknown, $"iteration {i}: {r.Outcome}");
            var s = session.GetStats();
            Assert.Equal(before + 1, s.Commands);
            Assert.Equal(1, s.Ok + s.Unknown);
        }
        Assert.Equal(iterations, logs.GetSnapshot().Count(l => l.Id.Id == 13));
    }

    [Theory]
    [InlineData(0xFFFFFFFFu, 0u, 0L)]
    [InlineData(0xFFFFFFFEu, 1u, 2L)]
    public async Task ResponseSequenceWrap_CountsGapModulo2Pow32(uint first, uint second, long missed)
    {
        await ConnectedAsync();
        await station.SendResponseAsync(TestPackets.Pong(7), responseSequence: first);
        await station.SendResponseAsync(TestPackets.Pong(7), responseSequence: second);
        await LogWait.ForEventAsync(logs, 21, 2); // both frames processed (unknown correlation)
        Assert.Equal(missed, session.GetStats().MissedResponseFrames);
    }

    [Fact]
    public async Task ResponseSequenceDuplicateOrBackwards_NotCountedAsMissed()
    {
        await ConnectedAsync();
        foreach (var seq in new uint[] { 5, 5, 3 })
            await station.SendResponseAsync(TestPackets.Pong(7), responseSequence: seq);
        await LogWait.ForEventAsync(logs, 21, 3);
        Assert.Equal(0, session.GetStats().MissedResponseFrames);
    }

    [Fact]
    public async Task ResponseSequenceRepeat_DoesNotMoveBaselineBack()
    {
        await ConnectedAsync();
        foreach (var seq in new uint[] { 10, 11, 10, 12 }) // 11 was seen, so 12 is the next frame, not a gap
            await station.SendResponseAsync(TestPackets.Pong(7), responseSequence: seq);
        await LogWait.ForEventAsync(logs, 21, 4);
        Assert.Equal(0, session.GetStats().MissedResponseFrames);
    }

    [Fact]
    public async Task UnknownCorrelationReply_CountedUnmatched()
    {
        await ConnectedAsync();
        var send = session.SendAsync(new SatelliteCommand.Ping(), ct);
        var cmd = await CommandAsync();
        await station.SendResponseAsync(TestPackets.Pong(cmd.CorrelationId + 1), responseSequence: 1);
        await LogWait.ForEventAsync(logs, 21);
        Assert.False(send.IsCompleted);
        Assert.Equal(1, session.GetStats().UnmatchedReplies);
        await station.SendResponseAsync(TestPackets.Pong(cmd.CorrelationId), responseSequence: 2);
        Assert.Equal(Outcome.Success, (await Done(send)).Outcome);
    }

    [Fact]
    public async Task AckAfterItsReply_LoggedNotUnmatched()
    {
        await ConnectedAsync();
        var send = session.SendAsync(new SatelliteCommand.Ping(), ct);
        var cmd = await CommandAsync();
        await station.SendResponseAsync(TestPackets.Pong(cmd.CorrelationId), responseSequence: 1);
        Assert.Equal(Outcome.Success, (await Done(send)).Outcome);
        await station.SendAckAsync(cmd.Sequence);
        await LogWait.ForEventAsync(logs, 11);
        Assert.Equal(0, session.GetStats().UnmatchedAcks);
        Assert.DoesNotContain(logs.GetSnapshot(), l => l.Id.Id == 20);
    }

    [Fact]
    public async Task BadCrcResponseFrame_ClosesSession_PayloadNeverUsed()
    {
        await ConnectedAsync();
        var send = session.SendAsync(new SatelliteCommand.Ping(), ct);
        var cmd = await CommandAsync();
        var bad = StationFrameCodec.Encode(1, 2_000, TestPackets.Pong(cmd.CorrelationId));
        bad[^1] ^= 0xFF; // a valid PONG inside, but the frame cannot be trusted (GS-005)
        await station.SendRawAsync(ChannelRole.Response, bad);
        var r = await Done(send);
        Assert.Equal((Outcome.OutcomeUnknown, UnknownCause.SessionLost), (r.Outcome, r.UnknownCause));
        Assert.Equal("response channel protocol error: BadCrc", r.Detail);
        Assert.Equal(SessionState.Closed, session.State);
    }

    [Fact]
    public async Task BadCrcAckFrame_ClosesSession()
    {
        await ConnectedAsync();
        var send = session.SendAsync(new SatelliteCommand.Ping(), ct);
        var cmd = await CommandAsync();
        var bad = StationFrameCodec.Encode(cmd.Sequence, 1_000, []);
        bad[^1] ^= 0xFF;
        await station.SendRawAsync(ChannelRole.Ack, bad);
        var r = await Done(send);
        Assert.Equal((Outcome.OutcomeUnknown, UnknownCause.SessionLost), (r.Outcome, r.UnknownCause));
        Assert.False(r.AckSeen); // the bad frame never counts as the ACK
        Assert.Equal("ack channel protocol error: BadCrc", r.Detail);
        Assert.Equal(SessionState.Closed, session.State);
    }

    [Fact]
    public async Task UnsolicitedPacket_Counted_NotInvalid()
    {
        await ConnectedAsync();
        var send = session.SendAsync(new SatelliteCommand.Ping(), ct);
        var cmd = await CommandAsync();
        await station.SendResponseAsync(TestPackets.Packet(0x90, [0xAE, 0x01, 0x00, 0x00]), responseSequence: 1);
        await LogWait.ForEventAsync(logs, 34);
        Assert.False(send.IsCompleted);
        await station.SendResponseAsync(TestPackets.Pong(cmd.CorrelationId), responseSequence: 2);
        Assert.Equal(Outcome.Success, (await Done(send)).Outcome);
        var s = session.GetStats();
        Assert.Equal((1, 0, 0L), (s.UnsolicitedPackets, s.InvalidPackets, s.MissedResponseFrames));
    }

    [Fact]
    public async Task OldCommandCompletingAfterReconnect_NotCountedInNewSession()
    {
        await ConnectedAsync();
        var gate = new GatedContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(gate); // SendAsync's continuation waits for the gate
        Task<CommandResult> send;
        try { send = session.SendAsync(new SatelliteCommand.Ping(), ct); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        await CommandAsync();
        await session.StopAsync();       // resolves the command; its bookkeeping is held back
        await ConnectedAsync();          // new session
        gate.Open();
        Assert.Equal(UnknownCause.SessionLost, (await Done(send)).UnknownCause);
        Assert.Equal(0, session.GetStats().Commands);
    }

    /// <summary>Holds every posted continuation until <see cref="Open"/>.</summary>
    private sealed class GatedContext : SynchronizationContext
    {
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Open() => _open.TrySetResult();
        public override void Post(SendOrPostCallback d, object? state) =>
            _open.Task.ContinueWith(_ => d(state), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }
}
