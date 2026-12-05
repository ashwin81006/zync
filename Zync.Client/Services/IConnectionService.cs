using Zync.Contracts.Models;

namespace Zync.Client.Services;

public record RemoteSessionCreated(string ServerUrl, string SessionId, string SessionToken);

public interface IConnectionService
{
    bool IsConnected { get; }
    string DefaultServerUrl { get; set; }

    event EventHandler<string>? PeerPaired;
    event EventHandler<BatchMetadataDto>? BatchApprovalRequested;
    event EventHandler<string>? BatchApproved;
    event EventHandler<string>? SessionCancelled;
    event EventHandler<string>? PeerDisconnected;

    Task<RemoteSessionCreated> CreateReceiverSessionAsync();
    Task JoinAsSenderAsync(string serverUrl, string sessionId, string sessionToken);
    Task SubmitBatchAsync(BatchMetadataDto batch);
    Task ApproveBatchAsync();
    Task RejectBatchAsync(string? reason = null);
    Task CancelSessionAsync(string? reason = null);
    Task DisconnectAsync();
}
