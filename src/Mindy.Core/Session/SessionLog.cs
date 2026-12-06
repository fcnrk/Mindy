using Microsoft.Extensions.Logging;
using Mindy.Core.Protocol;
using Mindy.Core.Transport;

namespace Mindy.Core.Session;

/// <summary>Session log events. EventIds are stable: tools and tests key on them, so never renumber.</summary>
internal static partial class SessionLog
{
    // Lifecycle 1–9
    [LoggerMessage(1, LogLevel.Debug, "Session {SessionId}: {Channel} channel connected")]
    public static partial void ChannelConnected(ILogger logger, string sessionId, ChannelRole channel);

    [LoggerMessage(2, LogLevel.Warning, "Session {SessionId}: connect failed on {Channel} channel: {Cause}")]
    public static partial void ConnectFailed(ILogger logger, string sessionId, ChannelRole channel, string cause, Exception? exception);

    [LoggerMessage(3, LogLevel.Information, "Session {SessionId}: ready")]
    public static partial void SessionReady(ILogger logger, string sessionId);

    [LoggerMessage(4, LogLevel.Warning, "Session {SessionId}: lost on {Channel} channel: {Cause}")]
    public static partial void SessionLost(ILogger logger, string sessionId, ChannelRole channel, string cause);

    [LoggerMessage(5, LogLevel.Information, "Session {SessionId}: stopped")]
    public static partial void SessionStopped(ILogger logger, string sessionId);

    [LoggerMessage(6, LogLevel.Error, "Session {SessionId}: internal error in {Source}")]
    public static partial void InternalError(ILogger logger, string sessionId, string source, Exception exception);

    // Commands 10–19
    [LoggerMessage(10, LogLevel.Debug, "Session {SessionId}: command {Command} written, sequence {Sequence}, correlation {CorrelationId}")]
    public static partial void CommandWritten(ILogger logger, string sessionId, string command, uint sequence, uint correlationId);

    [LoggerMessage(11, LogLevel.Debug, "Session {SessionId}: ACK for sequence {Sequence}, correlation {CorrelationId} after {ElapsedMs} ms")]
    public static partial void AckReceived(ILogger logger, string sessionId, uint sequence, uint correlationId, double elapsedMs);

    [LoggerMessage(12, LogLevel.Warning, "Session {SessionId}: no ACK for sequence {Sequence}, correlation {CorrelationId} within {ElapsedMs} ms")]
    public static partial void AckTimedOut(ILogger logger, string sessionId, uint sequence, uint correlationId, double elapsedMs);

    [LoggerMessage(13, LogLevel.Information, "Session {SessionId}: sequence {Sequence}, correlation {CorrelationId} completed {Outcome} ({Cause}) after {ElapsedMs} ms")]
    public static partial void CommandCompleted(ILogger logger, string sessionId, uint sequence, uint correlationId, string outcome, string? cause, double? elapsedMs);

    [LoggerMessage(14, LogLevel.Warning, "Session {SessionId}: no reply for sequence {Sequence}, correlation {CorrelationId} within {ElapsedMs} ms")]
    public static partial void ResponseTimedOut(ILogger logger, string sessionId, uint sequence, uint correlationId, double elapsedMs);

    // Unexpected traffic 20–29
    [LoggerMessage(20, LogLevel.Warning, "Session {SessionId}: unmatched ACK for sequence {Sequence}")]
    public static partial void UnmatchedAck(ILogger logger, string sessionId, uint sequence);

    [LoggerMessage(21, LogLevel.Warning, "Session {SessionId}: unmatched {ReplyType} reply, correlation {CorrelationId}")]
    public static partial void UnmatchedReply(ILogger logger, string sessionId, string replyType, uint correlationId);

    [LoggerMessage(22, LogLevel.Warning, "Session {SessionId}: unattributed satellite error {Code} ({Cause})")]
    public static partial void UnattributedError(ILogger logger, string sessionId, byte code, string? cause);

    [LoggerMessage(23, LogLevel.Warning, "Session {SessionId}: invalid satellite packet in response frame {Sequence}: {Cause}")]
    public static partial void InvalidPacket(ILogger logger, string sessionId, uint sequence, PacketError cause);

    [LoggerMessage(24, LogLevel.Warning, "Session {SessionId}: {Missed} response frame(s) missed before sequence {Sequence}")]
    public static partial void MissedResponseFrames(ILogger logger, string sessionId, long missed, uint sequence);

    [LoggerMessage(25, LogLevel.Warning, "Session {SessionId}: late reply for sequence {Sequence}, correlation {CorrelationId}")]
    public static partial void LateReply(ILogger logger, string sessionId, uint sequence, uint correlationId);

    // Steps (30–32, 35–39) and station/satellite noise the session survives (33–34)
    [LoggerMessage(30, LogLevel.Debug, "Session {SessionId}: connecting {Channel} channel to {Host}:{Port}")]
    public static partial void ConnectAttempt(ILogger logger, string sessionId, ChannelRole channel, string host, int port);

    [LoggerMessage(31, LogLevel.Debug, "Session {SessionId}: {Channel} frame received, sequence {Sequence}, {PayloadLength} payload bytes, station time {StationTimestampMs}")]
    public static partial void FrameReceived(ILogger logger, string sessionId, ChannelRole channel, uint sequence, int payloadLength, ulong stationTimestampMs);

    [LoggerMessage(32, LogLevel.Debug, "Session {SessionId}: command frame sent, sequence {Sequence}, correlation {CorrelationId}, {FrameLength} bytes")]
    public static partial void CommandFrameSent(ILogger logger, string sessionId, uint sequence, uint correlationId, int frameLength);

    [LoggerMessage(33, LogLevel.Warning, "Session {SessionId}: corrupt frame discarded on {Channel} channel, sequence {Sequence}: {Cause}")]
    public static partial void CorruptFrameDiscarded(ILogger logger, string sessionId, ChannelRole channel, uint? sequence, FrameError cause);

    [LoggerMessage(34, LogLevel.Information, "Session {SessionId}: unsolicited satellite packet in response frame {Sequence}, type {PacketType}, {Length} payload bytes")]
    public static partial void UnsolicitedPacket(ILogger logger, string sessionId, uint sequence, string packetType, int length);

    [LoggerMessage(35, LogLevel.Debug, "Session {SessionId}: deadlines armed for sequence {Sequence}: ACK {AckTimeoutMs} ms, reply {ResponseTimeoutMs} ms")]
    public static partial void DeadlinesArmed(ILogger logger, string sessionId, uint sequence, double ackTimeoutMs, double responseTimeoutMs);

    [LoggerMessage(36, LogLevel.Debug, "Session {SessionId}: state {From} -> {To}")]
    public static partial void StateChanged(ILogger logger, string? sessionId, SessionState from, SessionState to);

    [LoggerMessage(37, LogLevel.Debug, "Session {SessionId}: response frame {Sequence} decoded as {ReplyType}, correlation {CorrelationId}")]
    public static partial void ReplyDecoded(ILogger logger, string sessionId, uint sequence, uint correlationId, string replyType);

    [LoggerMessage(38, LogLevel.Debug, "Session {SessionId}: command rejected before the write: {Outcome} ({Reason})")]
    public static partial void SendRejected(ILogger logger, string? sessionId, string outcome, string reason);

    [LoggerMessage(40, LogLevel.Debug, "Session {SessionId}: response frame sequence {Sequence} is a duplicate or out of order (previous {Previous}); not counted as missed")]
    public static partial void ResponseSequenceOutOfOrder(ILogger logger, string sessionId, uint previous, uint sequence);

    /// <summary>Only when <see cref="StationOptions.LogFrameBytes"/> is set: frames carry satellite data.</summary>
    [LoggerMessage(39, LogLevel.Trace, "Session {SessionId}: {Channel} frame {Direction} {Hex}")]
    public static partial void FrameBytes(ILogger logger, string sessionId, ChannelRole channel, string direction, string hex);
}
