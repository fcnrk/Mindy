using Mindy.Core.Transport;

namespace Mindy.Core.Session;

public sealed record StationOptions
{
    private static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(10);

    public string Host { get; init; } = "127.0.0.1";
    public int CommandPort { get; init; } = 5001;
    public int AckPort { get; init; } = 5002;
    public int ResponsePort { get; init; } = 5003;
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan WriteTimeout { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan AckTimeout { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan ResponseTimeout { get; init; } = TimeSpan.FromSeconds(5); // mock: replies up to 3.73 s in a 160-command sample
    public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Log every frame sent and received as hex (event 39, Trace). Off by default: frames carry satellite data.</summary>
    public bool LogFrameBytes { get; init; }

    public int Port(ChannelRole role) => role switch
    {
        ChannelRole.Command => CommandPort,
        ChannelRole.Ack => AckPort,
        ChannelRole.Response => ResponsePort,
        _ => throw new ArgumentOutOfRangeException(nameof(role)),
    };

    /// <summary>Returns every problem found; empty when valid. Each message starts with the property name.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(Host)) errors.Add("Host must not be blank.");
        Port(nameof(CommandPort), CommandPort);
        Port(nameof(AckPort), AckPort);
        Port(nameof(ResponsePort), ResponsePort);
        Timeout(nameof(ConnectTimeout), ConnectTimeout);
        Timeout(nameof(WriteTimeout), WriteTimeout);
        Timeout(nameof(AckTimeout), AckTimeout);
        Timeout(nameof(ResponseTimeout), ResponseTimeout);
        Timeout(nameof(ShutdownTimeout), ShutdownTimeout);
        if (ResponseTimeout < AckTimeout)
            errors.Add($"ResponseTimeout must be at least AckTimeout (got {ResponseTimeout} < {AckTimeout}).");
        return errors;

        void Port(string name, int v)
        {
            if (v is < 1 or > 65535) errors.Add($"{name} must be between 1 and 65535 (got {v}).");
        }

        void Timeout(string name, TimeSpan v)
        {
            if (v <= TimeSpan.Zero || v > MaxTimeout) errors.Add($"{name} must be greater than 0 and at most 10 minutes (got {v}).");
        }
    }
}
