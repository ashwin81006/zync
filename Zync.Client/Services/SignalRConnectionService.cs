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
    public event EventHandler? BatchCompleted;
    public event EventHandler<string>? SessionCancelled;
    public event EventHandler<string>? PeerDisconnected;

    public async Task<RemoteSessionCreated> CreateReceiverSessionAsync()
    {
        var serverUrl = DefaultServerUrl;
        await ConnectAsync(serverUrl);

        var response = await _hubConnection!.InvokeAsync<SessionCreatedDto>("CreateSession");
        return new RemoteSessionCreated(serverUrl, response.SessionId, response.SessionToken);
    }

    public async Task JoinAsSenderAsync(string serverUrl, string sessionId, string sessionToken)
    {
        var targetUrl = string.IsNullOrWhiteSpace(serverUrl) ? DefaultServerUrl : serverUrl.TrimEnd('/');
        await ConnectAsync(targetUrl);
        await _hubConnection!.InvokeAsync("JoinSession", sessionId, sessionToken);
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
