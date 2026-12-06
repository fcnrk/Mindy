using System.Text.Json;
using System.Text.Json.Serialization;
using Mindy.Core.Protocol;
using Mindy.Core.Session;

namespace Mindy.Cli.Rendering;

/// <summary>One JSON object per result: camelCase fields, nulls omitted, enum values snake_case.</summary>
public static class JsonRenderer
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // output is never embedded in HTML
    };

    private sealed record SatelliteErrorDoc(int Code, string? Name);

    private sealed record Doc(string Outcome)
    {
        public string? Command { get; init; }
        public string? Metric { get; init; }
        public uint? Sequence { get; init; }
        public uint? CorrelationId { get; init; }
        public bool? AckSeen { get; init; }
        public bool? AckTimedOut { get; init; }
        public double? AckLatencyMs { get; init; }
        public double? ReplyMs { get; init; }
        public double? StationRoundTripMs { get; init; }
        public double? Value { get; init; }
        public string? Unit { get; init; }
        public SatelliteErrorDoc? SatelliteError { get; init; }
        public string? Cause { get; init; }
        public string? Reason { get; init; }
        public string? Channel { get; init; }
        public string? Detail { get; init; }
    }

    /// <param name="metricText">What the user typed, for a metric name the client could not resolve.</param>
    public static string Render(CommandResult r, string? metricText = null) => JsonSerializer.Serialize(new Doc(Snake(r.Outcome))
    {
        Command = r.Command is SatelliteCommand.Ping ? "ping" : "metric",
        Metric = r.Command is SatelliteCommand.GetMetric g && Metrics.TryGet((byte)g.Metric, out var info) ? info.CliName : metricText,
        Sequence = r.Sequence,
        CorrelationId = r.CorrelationId,
        AckSeen = r.AckSeen,
        AckTimedOut = r.AckTimedOut,
        AckLatencyMs = Ms(r.AckLatency),
        ReplyMs = Ms(r.ReplyTime),
        StationRoundTripMs = Ms(r.StationRoundTrip),
        // Same 2-decimal rounding as the human line, so a float32 21.3 is not 21.299999237060547; integers are unchanged.
        Value = r.Metric is { } m ? Math.Round(m.Value, 2, MidpointRounding.AwayFromZero) : null,
        Unit = r.Metric?.Info.Unit is { Length: > 0 } unit ? unit : null,
        SatelliteError = r.SatelliteErrorCode is { } code ? new(code, SatellitePacketCodec.ErrorName(code)) : null,
        Cause = r.UnknownCause is { } cause ? Snake(cause) : null,
        Reason = r.NotSentReason is { } reason ? Snake(reason) : null,
        Detail = r.Detail,
    }, Options);

    public static string RenderConnectFailure(StationConnectException e) => JsonSerializer.Serialize(new Doc("connection_failed")
    {
        Channel = Snake(e.Role),
        Detail = e.Reason,
    }, Options);

    private static string Snake<T>(T value) where T : struct, Enum => JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());

    private static double? Ms(TimeSpan? t) => t is { } v ? Math.Round(v.TotalMilliseconds, 3) : null;
}
