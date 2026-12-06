using System.Globalization;
using Mindy.Core.Protocol;
using Mindy.Core.Session;
using Mindy.Core.Transport;

namespace Mindy.Cli.Rendering;

/// <summary>Human-readable result lines (README "Output"). <c>color</c> only wraps the leading symbol in ANSI colour.</summary>
public sealed class HumanRenderer(bool color, StationOptions options)
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public string Render(CommandResult r) => r.Outcome switch
    {
        Outcome.Success => Lines(Ok(r.Metric is { } m ? $"{m.Info.DisplayName}: {Value(m)}" : "PONG"), Timing(r)),
        Outcome.SatelliteError => Lines(Fail("Satellite error: " + (SatellitePacketCodec.ErrorName(r.SatelliteErrorCode ?? 0) is { } name
            ? $"{name} (code {r.SatelliteErrorCode})"
            : $"unrecognised error (code {r.SatelliteErrorCode})")), Timing(r)),
        Outcome.NotSent => Fail("Not sent: " + (r.Detail ?? r.NotSentReason switch
        {
            NotSentReason.NotConnected => "not connected",
            NotSentReason.Cancelled => "cancelled",
            _ => "invalid command",
        })),
        Outcome.Busy => Fail("Busy: another command is in flight"),
        _ => Lines(
            Symbol("?", "33") + " Outcome unknown: " + r.UnknownCause switch
            {
                UnknownCause.WriteFailed => "write to the command channel failed" + Known(r.Detail),
                UnknownCause.SessionLost => "session lost before the reply" + Known(r.Detail),
                UnknownCause.Cancelled => "cancelled before the reply",
                _ => $"no reply within {options.ResponseTimeout.TotalSeconds.ToString(Inv)} s",
            } + (r.AckSeen ? " (ACK received)" : " (no ACK)"),
            $"  {(r.Command is SatelliteCommand.Ping ? "PING" : "GET_METRIC")} is read-only; sending it again is safe."),
    };

    /// <summary>The <c>status</c> lines (README "Operational information").</summary>
    public string RenderStatus(SessionStatsSnapshot s, SessionState state)
    {
        if (state != SessionState.Ready) return "not connected — type 'connect'";
        var up = s.Uptime ?? TimeSpan.Zero;
        var reply = s.ReplyAvg is null ? "-/-/-" : $"{Seconds(s.ReplyMin)}/{Seconds(s.ReplyAvg)}/{Seconds(s.ReplyMax)}";
        return Lines(
            $"session {s.SessionId} · up {(int)up.TotalHours:00}:{up.Minutes:00}:{up.Seconds:00} · commands {s.Commands} " +
            $"(ok {s.Ok}, satellite error {s.SatelliteErrors}, unknown {s.Unknown})",
            $"reply min/avg/max {reply} s · ack timeouts {s.AckTimeouts} · unmatched replies {s.UnmatchedReplies} · " +
            $"missed response frames {s.MissedResponseFrames}",
            $"unmatched acks {s.UnmatchedAcks} · unattributed errors {s.UnattributedErrors} · invalid packets {s.InvalidPackets} · " +
            $"unsolicited packets {s.UnsolicitedPackets}");
    }

    private static string Seconds(TimeSpan? t) => t?.TotalSeconds.ToString("0.00", Inv) ?? "-";

    public string RenderConnectFailure(StationConnectException e)
    {
        return Fail($"Connection failed: {e.Role.ToString().ToLowerInvariant()} channel {options.Host}:{options.Port(e.Role)} — {e.Reason}");
    }

    private string Ok(string text) => Symbol("✔", "32") + " " + text;
    private string Fail(string text) => Symbol("✖", "31") + " " + text;
    private string Symbol(string s, string ansi) => color ? $"\u001b[{ansi}m{s}\u001b[0m" : s;

    private static string Lines(params string[] lines) => string.Join(Environment.NewLine, lines);

    private static string Value(MetricReading m) =>
        m.Value.ToString("0.##", Inv) + (m.Info.Unit.Length == 0 ? "" : " " + m.Info.Unit);

    /// <summary>The specific cause the session recorded, when it has one (e.g. "write timed out").</summary>
    private static string Known(string? detail) => string.IsNullOrWhiteSpace(detail) ? "" : ": " + detail;

    private static string Timing(CommandResult r)
    {
        var parts = new List<string> { r.AckLatency is { } ack ? "ack " + Duration(ack) : "ack not seen" };
        if (r.ReplyTime is { } reply) parts.Add("reply " + Duration(reply));
        if (r.StationRoundTrip is { } rt) parts.Add($"ground→satellite→ground {Duration(rt)} (station clock)");
        return "  " + string.Join(" · ", parts);
    }

    private static string Duration(TimeSpan t) => t < TimeSpan.FromSeconds(1)
        ? $"{(int)t.TotalMilliseconds} ms"
        : t.TotalSeconds.ToString("0.00", Inv) + " s";
}
