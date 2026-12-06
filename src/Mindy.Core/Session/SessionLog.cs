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

    [LoggerMessage(6, LogLevel.Error, "Session {SessionId}: internal error on {Channel} channel")]
    public static partial void InternalError(ILogger logger, string sessionId, ChannelRole? channel, Exception exception);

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
}
