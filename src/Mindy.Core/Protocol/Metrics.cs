using System.Buffers.Binary;
using System.Globalization;

namespace Mindy.Core.Protocol;

/// <summary>Metric IDs (satellite metrics.h metric_id_t).</summary>
public enum MetricId : byte { ObcTemperature = 0x01, BatteryVoltage = 0x02, Uptime = 0x03, ResetCount = 0x04 }

/// <summary>Metric description. Width is the value size on the radio link; Unit is "" for a count.</summary>
public sealed record MetricInfo(MetricId Id, string CliName, string DisplayName, int Width, string Unit);

public static class Metrics
{
    // Types, widths and units from satellite metrics.h and SAT §4.
    public static IReadOnlyList<MetricInfo> All { get; } =
    [
        new(MetricId.ObcTemperature, "temperature", "OBC temperature", 4, "°C"), // float32
        new(MetricId.BatteryVoltage, "battery", "Battery voltage", 2, "mV"),     // uint16
        new(MetricId.Uptime, "uptime", "Uptime", 4, "s"),                        // uint32
        new(MetricId.ResetCount, "resets", "Reset count", 2, ""),                // uint16
    ];

    public static bool TryGet(byte id, out MetricInfo info)
    {
        info = All.FirstOrDefault(m => (byte)m.Id == id)!;
        return info is not null;
    }

    /// <summary>Accepts a CliName (case-insensitive) or the numeric ID "1".."4".</summary>
    public static bool TryParse(string text, out MetricInfo info)
    {
        info = All.FirstOrDefault(m => string.Equals(m.CliName, text, StringComparison.OrdinalIgnoreCase))!;
        if (info is not null) return true;
        return byte.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && TryGet(id, out info);
    }

    /// <summary>Little-endian value (satellite byte_order.h); value must be exactly the metric's width.</summary>
    public static double Decode(MetricId id, ReadOnlySpan<byte> value) => id switch
    {
        MetricId.ObcTemperature => BinaryPrimitives.ReadSingleLittleEndian(value),
        MetricId.BatteryVoltage or MetricId.ResetCount => BinaryPrimitives.ReadUInt16LittleEndian(value),
        MetricId.Uptime => BinaryPrimitives.ReadUInt32LittleEndian(value),
        _ => throw new ArgumentOutOfRangeException(nameof(id)),
    };
}
