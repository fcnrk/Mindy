using Xunit;
using System.Net;
using System.Net.Sockets;
using Mindy.Core.Session;
using Mindy.Core.Transport;

namespace Mindy.Tests.Transport;

public class TcpStationConnectorTests
{
    private static TcpListener Listen()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return l;
    }

    private static int Port(TcpListener l) => ((IPEndPoint)l.LocalEndpoint).Port;

    [Fact]
    public async Task ConnectsToEachRolePort()
    {
        var ct = TestContext.Current.CancellationToken;
        var cmd = Listen(); var ack = Listen(); var resp = Listen();
        try
        {
            var connector = new TcpStationConnector(new StationOptions
            {
                CommandPort = Port(cmd), AckPort = Port(ack), ResponsePort = Port(resp),
            });
            foreach (var (role, l) in new[] { (ChannelRole.Command, cmd), (ChannelRole.Ack, ack), (ChannelRole.Response, resp) })
            {
                var accept = l.AcceptTcpClientAsync(ct).AsTask();
                await using var stream = await connector.ConnectAsync(role, ct);
                using var server = await accept;
                Assert.True(stream.CanWrite);
            }
        }
        finally { cmd.Stop(); ack.Stop(); resp.Stop(); }
    }

    [Fact]
    public async Task RefusedPort_ThrowsSocketException()
    {
        var l = Listen();
        var port = Port(l);
        l.Stop();
        var connector = new TcpStationConnector(new StationOptions { CommandPort = port });
        await Assert.ThrowsAsync<SocketException>(async () =>
            await connector.ConnectAsync(ChannelRole.Command, TestContext.Current.CancellationToken));
    }
}
