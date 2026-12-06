using Mindy.Core.Protocol;

namespace Mindy.Core.Session;

public abstract record SatelliteCommand
{
    private SatelliteCommand() { }

    public sealed record Ping : SatelliteCommand;
    public sealed record GetMetric(MetricId Metric) : SatelliteCommand;
}

public enum Outcome { Success, SatelliteError, NotSent, Busy, OutcomeUnknown }
public enum UnknownCause { Timeout, WriteFailed, SessionLost, Cancelled }
public enum NotSentReason { NotConnected, Cancelled, InvalidCommand }

public sealed record MetricReading(MetricInfo Info, double Value);

public sealed record CommandResult(Outcome Outcome, SatelliteCommand Command)
{
    public uint? Sequence { get; init; }
    public uint? CorrelationId { get; init; }
    public bool AckSeen { get; init; }
    public bool AckTimedOut { get; init; }
    public TimeSpan? AckLatency { get; init; }
    public TimeSpan? ReplyTime { get; init; }
    public TimeSpan? StationRoundTrip { get; init; }
    public MetricReading? Metric { get; init; }
    public byte? SatelliteErrorCode { get; init; }
    public UnknownCause? UnknownCause { get; init; }
    public NotSentReason? NotSentReason { get; init; }
    public string? Detail { get; init; }
}
