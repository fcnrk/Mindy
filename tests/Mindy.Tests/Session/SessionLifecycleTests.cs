using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Time.Testing;
using Mindy.Core.Protocol;
using Mindy.Core.Session;
using Mindy.Core.Transport;
using Mindy.Tests.Support;
using Xunit;

namespace Mindy.Tests.Session;

public sealed class SessionLifecycleTests : IAsyncDisposable
{
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;
    private readonly InMemoryStation station = new();
    private readonly FakeTimeProvider time = new();
    private readonly FakeLogCollector logs = new();
    private readonly StationSession session;
    private readonly TaskCompletionSource<SessionLostInfo> lostTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int lostCount;

    public SessionLifecycleTests()
    {
        session = new StationSession(new StationOptions(), station, time, new FakeLogger<StationSession>(logs), new IdAllocator(100, 500));
        session.SessionLost += info =>
        {
            Interlocked.Increment(ref lostCount);
            lostTcs.TrySetResult(info);
        };
    }

    public ValueTask DisposeAsync() => session.DisposeAsync();

    /// <summary>Real-time cap only guards against a hang; the event itself is what we wait for.</summary>
    private Task<SessionLostInfo> Lost() => lostTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

    private async Task ConnectedAsync() => Assert.True(await session.ConnectAsync(ct));

    [Fact]
    public async Task Connect_OpensThreeChannels_StateReady()
    {
        Assert.True(await session.ConnectAsync(ct));
        Assert.Equal(SessionState.Ready, session.State);
        Assert.Equal(3, station.ClientStreams.Count);
        Assert.False(await session.ConnectAsync(ct));
    }

    [Fact]
    public async Task Connect_OneRoleRefused_DisposesOthers_NamesRole()
    {
        station.OnConnect = (r, _) => r == ChannelRole.Ack ? throw new SocketException((int)SocketError.ConnectionRefused) : Task.CompletedTask;
        var ex = await Assert.ThrowsAsync<StationConnectException>(() => session.ConnectAsync(ct).AsTask());
        Assert.Equal(ChannelRole.Ack, ex.Role);
        Assert.Equal("connection refused", ex.Reason);
        Assert.Equal(2, station.ClientStreams.Count);
        Assert.All(station.ClientStreams, s => Assert.True(s.Disposed));
        Assert.Equal(SessionState.Disconnected, session.State);
    }

    [Fact]
    public async Task Connect_StalledRole_TimesOutAfterConnectTimeout()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        station.OnConnect = async (r, token) =>
        {
            if (r != ChannelRole.Response) return;
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        var connect = session.ConnectAsync(ct).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(connect.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(5));
        var ex = await Assert.ThrowsAsync<StationConnectException>(() => connect);
        Assert.Equal(ChannelRole.Response, ex.Role);
        Assert.Contains("timed out", ex.Reason);
        Assert.Equal(2, station.ClientStreams.Count);
        Assert.All(station.ClientStreams, s => Assert.True(s.Disposed));
        Assert.Equal(SessionState.Disconnected, session.State);
    }

    [Fact]
    public async Task PeerClosesAckChannel_SessionLost_AllStreamsDisposed()
    {
        await ConnectedAsync();
        station.Close(ChannelRole.Ack);
        var lost = await Lost();
        Assert.Equal(ChannelRole.Ack, lost.Role);
        Assert.Equal("closed by peer", lost.Cause);
        Assert.Equal(SessionState.Closed, session.State);
        Assert.All(station.ClientStreams, s => Assert.True(s.Disposed));
    }

    [Fact]
    public async Task PeerClosesCommandChannel_DetectedWhileIdle()
    {
        await ConnectedAsync();
        station.Close(ChannelRole.Command);
        var lost = await Lost();
        Assert.Equal(ChannelRole.Command, lost.Role);
        Assert.Equal("closed by peer", lost.Cause);
        Assert.Equal(SessionState.Closed, session.State);
    }

    [Fact]
    public async Task BytesOnCommandChannel_AreProtocolError()
    {
        await ConnectedAsync();
        await station.SendRawAsync(ChannelRole.Command, [1]);
        var lost = await Lost();
        Assert.Equal(ChannelRole.Command, lost.Role);
        Assert.Contains(nameof(FrameError.UnexpectedData), lost.Cause);
    }

    [Fact]
    public async Task CorruptFrameOnResponseChannel_SessionLost()
    {
        await ConnectedAsync();
        var frame = StationFrameCodec.Encode(1, 2_000, TestPackets.Pong(500));
        frame[0] ^= 0xFF; // bad magic: the next frame boundary cannot be trusted
        await station.SendRawAsync(ChannelRole.Response, frame);
        var lost = await Lost();
        Assert.Equal(ChannelRole.Response, lost.Role);
        Assert.Contains(nameof(FrameError.BadMagic), lost.Cause);
    }

    [Fact]
    public async Task BadMagicOnAckChannel_SessionLost()
    {
        await ConnectedAsync();
        var frame = StationFrameCodec.Encode(1, 0, []);
        frame[0] ^= 0xFF;
        await station.SendRawAsync(ChannelRole.Ack, frame);
        var lost = await Lost();
        Assert.Equal(ChannelRole.Ack, lost.Role);
        Assert.Contains(nameof(FrameError.BadMagic), lost.Cause);
    }

    [Fact]
    public async Task NonEmptyAckPayload_SessionLost()
    {
        await ConnectedAsync();
        await station.SendRawAsync(ChannelRole.Ack, StationFrameCodec.Encode(1, 0, [9]));
        var lost = await Lost();
        Assert.Equal(ChannelRole.Ack, lost.Role);
        Assert.Contains(nameof(FrameError.NonEmptyAckPayload), lost.Cause);
    }

    [Fact]
    public async Task ValidFramesWhileIdle_KeepSessionReady()
    {
        await ConnectedAsync();
        await station.SendAckAsync(42);
        await station.SendResponseAsync(TestPackets.Pong(7), responseSequence: 1);
        // A later loss proves both readers consumed the frames above without tearing down.
        station.Close(ChannelRole.Response);
        var lost = await Lost();
        Assert.Equal(ChannelRole.Response, lost.Role);
        Assert.Equal("closed by peer", lost.Cause);
    }

    [Fact]
    public async Task UnexpectedReaderException_TearsDownSession()
    {
        await ConnectedAsync();
        station.FailNextRead(ChannelRole.Response, new InvalidOperationException("boom"));
        var lost = await Lost();
        Assert.Equal(ChannelRole.Response, lost.Role);
        Assert.StartsWith("internal error: boom", lost.Cause);
        Assert.Equal(SessionState.Closed, session.State);
        Assert.All(station.ClientStreams, s => Assert.True(s.Disposed));
        Assert.Contains(logs.GetSnapshot(), r => r.Level == LogLevel.Error && r.Exception is InvalidOperationException);
    }

    [Fact]
    public async Task StationRestart_AllChannelsClose_RaisesSessionLostOnce()
    {
        await ConnectedAsync();
        station.Close(ChannelRole.Command);
        station.Close(ChannelRole.Ack);
        station.Close(ChannelRole.Response);
        await Lost();
        await session.StopAsync();
        Assert.Equal(1, lostCount);
        Assert.Single(logs.GetSnapshot(), r => r.Id.Id == 4);
    }

    [Fact]
    public async Task Stop_IsIdempotent_NoSessionLostEvent()
    {
        await ConnectedAsync();
        await session.StopAsync();
        await session.StopAsync();
        Assert.Equal(SessionState.Closed, session.State);
        Assert.Equal(0, lostCount);
        Assert.All(station.ClientStreams, s => Assert.True(s.Disposed));
        Assert.Single(logs.GetSnapshot(), r => r.Id.Id == 5);
    }

    [Fact]
    public async Task Stop_DuringConnect_NothingComesAlive()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        station.OnConnect = async (r, token) =>
        {
            if (r != ChannelRole.Response) return;
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        var connect = session.ConnectAsync(ct).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await session.StopAsync();
        release.TrySetResult();
        await Assert.ThrowsAsync<OperationCanceledException>(() => connect);
        Assert.Equal(SessionState.Closed, session.State);
        Assert.Equal(3, station.ClientStreams.Count);
        Assert.All(station.ClientStreams, s => Assert.True(s.Disposed));
        Assert.True(await session.ConnectAsync(ct)); // a later connect still works
    }

    [Fact]
    public async Task Connect_AfterDispose_Throws()
    {
        await session.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.ConnectAsync(ct).AsTask());
        Assert.Empty(station.ClientStreams);
    }

    [Fact]
    public async Task Reconnect_AfterLoss_NewSessionId_NewStreams()
    {
        await ConnectedAsync();
        var first = session.SessionId;
        station.Close(ChannelRole.Ack);
        await Lost();
        Assert.True(await session.ConnectAsync(ct));
        Assert.Equal(SessionState.Ready, session.State);
        Assert.NotEqual(first, session.SessionId);
        Assert.Equal(6, station.ClientStreams.Count);
        Assert.All(station.ClientStreams.Take(3), s => Assert.True(s.Disposed));
        Assert.All(station.ClientStreams.Skip(3), s => Assert.False(s.Disposed));
    }

    [Fact]
    public async Task Connect_LogsChannelAndReadyEvents()
    {
        await ConnectedAsync();
        var id = session.SessionId;
        Assert.Matches("^[0-9a-f]{8}$", id);
        var records = logs.GetSnapshot();
        Assert.Equal(3, records.Count(r => r.Id.Id == 1 && r.GetStructuredStateValue("SessionId") == id));
        Assert.Single(records, r => r.Id.Id == 3 && r.GetStructuredStateValue("SessionId") == id);
    }

    [Fact]
    public async Task GetStats_ReportsSessionAndUptime()
    {
        Assert.Null(session.GetStats().Uptime);
        await ConnectedAsync();
        time.Advance(TimeSpan.FromSeconds(7));
        var s = session.GetStats();
        Assert.Equal(session.SessionId, s.SessionId);
        Assert.Equal(TimeSpan.FromSeconds(7), s.Uptime);
        Assert.Equal(0, s.Commands);
    }
}
