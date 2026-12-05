using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Zync.Server.Services;

public class UdpDiscoveryService : BackgroundService
{
    public const int DiscoveryPort = 5051;
    private const string DiscoverRequest = "ZYNC_DISCOVER";
    private const string DiscoverResponse = "ZYNC_SERVER|5050";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var udp = new UdpClient(DiscoveryPort);
        udp.EnableBroadcast = true;

        var responseBytes = Encoding.UTF8.GetBytes(DiscoverResponse);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(stoppingToken);
                var message = Encoding.UTF8.GetString(result.Buffer).Trim();
                if (string.Equals(message, DiscoverRequest, StringComparison.Ordinal))
                {
                    await udp.SendAsync(responseBytes, responseBytes.Length, result.RemoteEndPoint);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Ignore transient UDP socket errors and keep listening
            }
        }
    }
}
