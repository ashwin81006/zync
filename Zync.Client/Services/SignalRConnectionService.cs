using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.AspNetCore.SignalR.Client;
using Zync.Contracts.Models;

namespace Zync.Client.Services;

public class SignalRConnectionService : IConnectionService
{
    private HubConnection? _hubConnection;
    private string _defaultServerUrl = DetectLocalServerUrl();

    public bool IsConnected => _hubConnection?.State == HubConnectionState.Connected;
    public string ActiveServerUrl { get; private set; } = string.Empty;

    public string DefaultServerUrl
    {
        get => _defaultServerUrl;
        set => _defaultServerUrl = string.IsNullOrWhiteSpace(value)
            ? DetectLocalServerUrl()
            : value.TrimEnd('/');
    }

    public event EventHandler<string>? PeerPaired;
    public event EventHandler<BatchMetadataDto>? BatchApprovalRequested;
    public event EventHandler<TransferApprovedDto>? BatchApproved;
    public event EventHandler<UploadedItemDto>? ItemAvailable;
    public event EventHandler<TransferProgressDto>? ReceiveProgressChanged
    {
        add { }
        remove { }
    }
    public event EventHandler? BatchCompleted;
    public event EventHandler<string>? SessionCancelled;
    public event EventHandler<string>? PeerDisconnected;

    public async Task<RemoteSessionCreated> CreateReceiverSessionAsync()
    {
        var serverUrl = await ResolveServerUrlAsync();
        await ConnectAsync(serverUrl);

        var response = await _hubConnection!.InvokeAsync<SessionCreatedDto>("CreateSession");
        return new RemoteSessionCreated(serverUrl, response.SessionId, response.SessionToken);
    }

    private async Task<string> ResolveServerUrlAsync()
    {
#if WINDOWS || MACCATALYST
        var local = DetectLocalServerUrl();
        _defaultServerUrl = local;
        return local;
#else
        var discovered = await DiscoverServerViaUdpAsync();
        if (!string.IsNullOrWhiteSpace(discovered))
        {
            _defaultServerUrl = discovered;
            Preferences.Default.Set("zync_last_server_url", discovered);
            return discovered;
        }

        var cached = Preferences.Default.Get("zync_last_server_url", string.Empty);
        if (!string.IsNullOrWhiteSpace(cached))
        {
            _defaultServerUrl = cached;
            return cached;
        }

        throw new InvalidOperationException("Could not find your PC on Wi-Fi. Ensure Zync.Server is running on your PC (port 5050/5051) and both devices are on the same network.");
#endif
    }

    private static async Task<string?> DiscoverServerViaUdpAsync()
    {
        try
        {
            using var udp = new UdpClient(0);
            udp.EnableBroadcast = true;

            var requestBytes = System.Text.Encoding.UTF8.GetBytes("ZYNC_DISCOVER");
            var targets = GetBroadcastEndpoints(5051);

            foreach (var endpoint in targets)
            {
                try
                {
                    await udp.SendAsync(requestBytes, requestBytes.Length, endpoint);
                }
                catch
                {
                    // Ignore per-interface send errors
                }
            }

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var result = await udp.ReceiveAsync(cts.Token);
            var reply = System.Text.Encoding.UTF8.GetString(result.Buffer).Trim();

            if (reply.StartsWith("ZYNC_SERVER|", StringComparison.Ordinal))
            {
                var portPart = reply["ZYNC_SERVER|".Length..];
                if (int.TryParse(portPart, out int port))
                    return $"http://{result.RemoteEndPoint.Address}:{port}";
            }
        }
        catch
        {
            // Timed out or blocked
        }

        return null;
    }

    private static List<IPEndPoint> GetBroadcastEndpoints(int port)
    {
        var endpoints = new List<IPEndPoint>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                foreach (var addr in ni.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork ||
                        IPAddress.IsLoopback(addr.Address))
                        continue;

                    byte[] ipBytes = addr.Address.GetAddressBytes();
                    if (ipBytes[0] == 169 && ipBytes[1] == 254)
                        continue;

                    // Compute subnet broadcast (/24 fallback if IPv4Mask is unavailable on Android)
                    byte[] maskBytes = [255, 255, 255, 0];
                    try
                    {
                        if (addr.IPv4Mask is not null && !addr.IPv4Mask.Equals(IPAddress.Any))
                            maskBytes = addr.IPv4Mask.GetAddressBytes();
                    }
                    catch
                    {
                        // Use /24 fallback
                    }

                    byte[] bcastBytes = new byte[4];
                    for (int i = 0; i < 4; i++)
                        bcastBytes[i] = (byte)(ipBytes[i] | ~maskBytes[i]);

                    var bcastIp = new IPAddress(bcastBytes);
                    if (seen.Add(bcastIp.ToString()))
                        endpoints.Add(new IPEndPoint(bcastIp, port));
                }
            }
        }
        catch
        {
            // Fallback to global broadcast below
        }

        if (seen.Add(IPAddress.Broadcast.ToString()))
            endpoints.Add(new IPEndPoint(IPAddress.Broadcast, port));

        return endpoints;
    }

    public async Task JoinAsSenderAsync(string serverUrl, string sessionId, string sessionToken)
    {
        var targetUrl = string.IsNullOrWhiteSpace(serverUrl) ? DefaultServerUrl : serverUrl.TrimEnd('/');
        await ConnectAsync(targetUrl);
        await _hubConnection!.InvokeAsync("JoinSession", sessionId, sessionToken);
        Preferences.Default.Set("zync_last_server_url", targetUrl);
    }

    public async Task SubmitBatchAsync(BatchMetadataDto batch)
    {
        EnsureConnected();
        await _hubConnection!.InvokeAsync("SubmitBatch", batch);
    }

    public async Task<TransferApprovedDto> ApproveBatchAsync()
    {
        EnsureConnected();
        return await _hubConnection!.InvokeAsync<TransferApprovedDto>("ApproveBatch");
    }

    public async Task NotifyItemUploadedAsync(UploadedItemDto item)
    {
        EnsureConnected();
        await _hubConnection!.InvokeAsync("NotifyItemUploaded", item);
    }

    public async Task ConfirmBatchCompletedAsync()
    {
        EnsureConnected();
        await _hubConnection!.InvokeAsync("ConfirmBatchCompleted");
    }

    public async Task RejectBatchAsync(string? reason = null)
    {
        if (IsConnected)
            await _hubConnection!.InvokeAsync("RejectBatch", reason);
        await DisconnectAsync();
    }

    public async Task CancelSessionAsync(string? reason = null)
    {
        if (IsConnected)
            await _hubConnection!.InvokeAsync("CancelSession", reason);
        await DisconnectAsync();
    }

    public async Task DisconnectAsync()
    {
        if (_hubConnection is not null)
        {
            await _hubConnection.DisposeAsync();
            _hubConnection = null;
        }
        ActiveServerUrl = string.Empty;
    }

    private async Task ConnectAsync(string serverUrl)
    {
        await DisconnectAsync();

        var normalized = serverUrl.TrimEnd('/');
        var hubUrl = $"{normalized}/hubs/transfer";
        _hubConnection = new HubConnectionBuilder()
            .WithUrl(hubUrl)
            .Build();

        _hubConnection.On<string>("PeerPaired", sessionId => PeerPaired?.Invoke(this, sessionId));
        _hubConnection.On<BatchMetadataDto>("BatchApprovalRequested", batch => BatchApprovalRequested?.Invoke(this, batch));
        _hubConnection.On<TransferApprovedDto>("BatchApproved", approved => BatchApproved?.Invoke(this, approved));
        _hubConnection.On<UploadedItemDto>("ItemAvailable", item => ItemAvailable?.Invoke(this, item));
        _hubConnection.On("BatchCompleted", () => BatchCompleted?.Invoke(this, EventArgs.Empty));
        _hubConnection.On<string>("SessionCancelled", reason => SessionCancelled?.Invoke(this, reason));
        _hubConnection.On<string>("PeerDisconnected", reason => PeerDisconnected?.Invoke(this, reason));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await _hubConnection.StartAsync(cts.Token);
            ActiveServerUrl = normalized;
        }
        catch (OperationCanceledException)
        {
            await DisconnectAsync();
            throw new TimeoutException($"Could not reach the receiving device at {normalized}. Ensure both devices are on the same Wi-Fi.");
        }
        catch
        {
            await DisconnectAsync();
            throw;
        }
    }

    private void EnsureConnected()
    {
        if (!IsConnected)
            throw new InvalidOperationException("Not connected to Zync.");
    }

    private static string DetectLocalServerUrl()
    {
        try
        {
            var candidates = new List<(int Priority, string Ip)>();

            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                    continue;

                var props = ni.GetIPProperties();
                bool hasGateway = false;
                if (OperatingSystem.IsWindows() || OperatingSystem.IsMacCatalyst())
                {
                    hasGateway = props.GatewayAddresses.Any(g =>
                        g.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(g.Address) &&
                        !g.Address.Equals(IPAddress.Any));
                }

                foreach (var addr in props.UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork ||
                        IPAddress.IsLoopback(addr.Address))
                        continue;

                    byte[] bytes = addr.Address.GetAddressBytes();
                    if (bytes[0] == 169 && bytes[1] == 254)
                        continue;

                    int priority = 0;
                    if (hasGateway) priority += 10;
                    if (ni.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet)
                        priority += 5;

                    candidates.Add((priority, addr.Address.ToString()));
                }
            }

            var best = candidates.OrderByDescending(c => c.Priority).FirstOrDefault();
            if (!string.IsNullOrEmpty(best.Ip))
                return $"http://{best.Ip}:5050";
        }
        catch
        {
            // Fallback below
        }

        return "http://localhost:5050";
    }

    private sealed record SessionCreatedDto(string SessionId, string SessionToken);
}
