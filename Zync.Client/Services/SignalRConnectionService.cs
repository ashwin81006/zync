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

    public string DefaultServerUrl
    {
        get => _defaultServerUrl;
        set => _defaultServerUrl = string.IsNullOrWhiteSpace(value)
            ? DetectLocalServerUrl()
            : value.TrimEnd('/');
    }

    public event EventHandler<string>? PeerPaired;
    public event EventHandler<BatchMetadataDto>? BatchApprovalRequested;
    public event EventHandler<string>? BatchApproved;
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

    public async Task ApproveBatchAsync()
    {
        EnsureConnected();
        await _hubConnection!.InvokeAsync("ApproveBatch");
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
    }

    private async Task ConnectAsync(string serverUrl)
    {
        await DisconnectAsync();

        var hubUrl = $"{serverUrl.TrimEnd('/')}/hubs/transfer";
        _hubConnection = new HubConnectionBuilder()
            .WithUrl(hubUrl)
            .Build();

        _hubConnection.On<string>("PeerPaired", sessionId => PeerPaired?.Invoke(this, sessionId));
        _hubConnection.On<BatchMetadataDto>("BatchApprovalRequested", batch => BatchApprovalRequested?.Invoke(this, batch));
        _hubConnection.On<string>("BatchApproved", sessionId => BatchApproved?.Invoke(this, sessionId));
        _hubConnection.On<string>("SessionCancelled", reason => SessionCancelled?.Invoke(this, reason));
        _hubConnection.On<string>("PeerDisconnected", reason => PeerDisconnected?.Invoke(this, reason));

        await _hubConnection.StartAsync();
    }

    private void EnsureConnected()
    {
        if (!IsConnected)
            throw new InvalidOperationException("Not connected to Zync.Server.");
    }

    private static string DetectLocalServerUrl()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                var props = ni.GetIPProperties();
                foreach (var addr in props.UnicastAddresses)
                {
                    if (addr.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !System.Net.IPAddress.IsLoopback(addr.Address))
                    {
                        return $"http://{addr.Address}:5050";
                    }
                }
            }
        }
        catch
        {
            // Fallback below
        }

        return "http://localhost:5050";
    }

    private sealed record SessionCreatedDto(string SessionId, string SessionToken);
}
