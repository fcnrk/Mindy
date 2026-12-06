namespace Mindy.Core.Session;

public sealed record SessionStatsSnapshot(string? SessionId, TimeSpan? Uptime, int Commands, int Ok, int SatelliteErrors, int Unknown,
    int AckTimeouts, int UnmatchedAcks, int UnmatchedReplies, int UnattributedErrors, int InvalidPackets, long MissedResponseFrames,
    TimeSpan? ReplyMin, TimeSpan? ReplyAvg, TimeSpan? ReplyMax);

/// <summary>Per-session counters for <c>status</c>. Thread-safe: every access goes through one lock.</summary>
internal sealed class SessionStats
{
    private readonly Lock _gate = new();
    private int _commands, _ok, _satelliteErrors, _unknown, _ackTimeouts, _unmatchedAcks, _unmatchedReplies, _unattributedErrors, _invalidPackets;
    private long _missedResponseFrames;
    private int _replies;
    private TimeSpan _replyTotal;
    private TimeSpan? _replyMin, _replyMax;

    public void Reset()
    {
        lock (_gate)
        {
            _commands = _ok = _satelliteErrors = _unknown = _ackTimeouts = _unmatchedAcks = _unmatchedReplies = _unattributedErrors = _invalidPackets = 0;
            _missedResponseFrames = 0;
            _replies = 0;
            _replyTotal = TimeSpan.Zero;
            _replyMin = _replyMax = null;
        }
    }

    public SessionStatsSnapshot Snapshot(string? sessionId, TimeSpan? uptime)
    {
        lock (_gate)
        {
            return new(sessionId, uptime, _commands, _ok, _satelliteErrors, _unknown, _ackTimeouts, _unmatchedAcks, _unmatchedReplies,
                _unattributedErrors, _invalidPackets, _missedResponseFrames, _replyMin, _replies == 0 ? null : _replyTotal / _replies, _replyMax);
        }
    }
}
