using System.Net.Sockets;
using Mindy.Core.Session;

namespace Mindy.Core.Transport;

public enum ChannelRole { Command, Ack, Response }

public interface IStationConnector
{
    ValueTask<Stream> ConnectAsync(ChannelRole role, CancellationToken ct);
}

public sealed class TcpStationConnector(StationOptions options) : IStationConnector
{
    /// <summary>Disposing the returned stream closes the socket (NetworkStream owns it).</summary>
    public async ValueTask<Stream> ConnectAsync(ChannelRole role, CancellationToken ct)
    {
        var port = role switch
        {
            ChannelRole.Command => options.CommandPort,
            ChannelRole.Ack => options.AckPort,
            ChannelRole.Response => options.ResponsePort,
            _ => throw new ArgumentOutOfRangeException(nameof(role)),
        };
        var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(options.Host, port, ct);
            return client.GetStream();
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}
