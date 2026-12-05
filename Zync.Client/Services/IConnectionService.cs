using Zync.Contracts.Models;

namespace Zync.Client.Services;

public record RemoteSessionCreated(string ServerUrl, string SessionId, string SessionToken);

public interface IConnectionService
{
    bool IsConnected { get; }
    string DefaultServerUrl { get; set; }
    string ActiveServerUrl { get; }

    event EventHandler<string>? PeerPaired;
    event EventHandler<BatchMetadataDto>? BatchApprovalRequested;
    event EventHandler<TransferApprovedDto>? BatchApproved;
    event EventHandler<UploadedItemDto>? ItemAvailable;
    event EventHandler<TransferProgressDto>? ReceiveProgressChanged;
    event EventHandler? BatchCompleted;
    event EventHandler<string>? SessionCancelled;
    event EventHandler<string>? PeerDisconnected;

    Task<RemoteSessionCreated> CreateReceiverSessionAsync();
    Task JoinAsSenderAsync(string serverUrl, string sessionId, string sessionToken);
    Task SubmitBatchAsync(BatchMetadataDto batch);
    Task<TransferApprovedDto> ApproveBatchAsync();
    Task NotifyItemUploadedAsync(UploadedItemDto item);
    Task ConfirmBatchCompletedAsync();
    Task RejectBatchAsync(string? reason = null);
    Task CancelSessionAsync(string? reason = null);
    Task DisconnectAsync();
}
