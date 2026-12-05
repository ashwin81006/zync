using Microsoft.AspNetCore.SignalR;
using Zync.Contracts.Models;
using Zync.Server.Services;

namespace Zync.Server.Hubs;

public record SessionCreatedResponse(string SessionId, string SessionToken);

public class TransferHub : Hub
{
    private readonly ServerSessionManager _sessionManager;

    public TransferHub(ServerSessionManager sessionManager)
    {
        _sessionManager = sessionManager;
    }

    public SessionCreatedResponse CreateSession()
    {
        var session = _sessionManager.CreateSession(Context.ConnectionId);
        return new SessionCreatedResponse(session.SessionId, session.SessionToken);
    }

    public async Task JoinSession(string sessionId, string sessionToken)
    {
        var (success, session, error) = _sessionManager.JoinSession(sessionId, sessionToken, Context.ConnectionId);
        if (!success || session is null)
            throw new HubException(error ?? "Unable to join session.");

        await Clients.Client(session.ReceiverConnectionId).SendAsync("PeerPaired", session.SessionId);
    }

    public async Task SubmitBatch(BatchMetadataDto batch)
    {
        var (success, session, error) = _sessionManager.SubmitBatch(Context.ConnectionId, batch);
        if (!success || session is null)
            throw new HubException(error ?? "Unable to submit batch.");

        await Clients.Client(session.ReceiverConnectionId).SendAsync("BatchApprovalRequested", batch);
    }

    public async Task<TransferApprovedDto> ApproveBatch()
    {
        var (success, session, error) = _sessionManager.ApproveBatch(Context.ConnectionId);
        if (!success || session is null || string.IsNullOrEmpty(session.SenderConnectionId))
            throw new HubException(error ?? "Unable to approve batch.");

        var approved = new TransferApprovedDto(session.SessionId, session.TransferSecret);
        await Clients.Client(session.SenderConnectionId).SendAsync("BatchApproved", approved);
        return approved;
    }

    public async Task NotifyItemUploaded(UploadedItemDto item)
    {
        var (success, session, error) = _sessionManager.MarkItemUploaded(Context.ConnectionId);
        if (!success || session is null)
            throw new HubException(error ?? "Unable to notify item upload.");

        await Clients.Client(session.ReceiverConnectionId).SendAsync("ItemAvailable", item);
    }

    public async Task ConfirmBatchCompleted()
    {
        var (success, senderId, error) = _sessionManager.ConfirmBatchCompleted(Context.ConnectionId);
        if (!success)
            throw new HubException(error ?? "Unable to complete batch.");

        if (!string.IsNullOrEmpty(senderId))
        {
            await Clients.Client(senderId).SendAsync("BatchCompleted");
        }
    }

    public async Task RejectBatch(string? reason = null)
    {
        var (_, peerId) = _sessionManager.CloseSessionForConnection(Context.ConnectionId);
        if (!string.IsNullOrEmpty(peerId))
        {
            await Clients.Client(peerId).SendAsync("SessionCancelled", reason ?? "Batch rejected by receiver.");
        }
    }

    public async Task CancelSession(string? reason = null)
    {
        var (_, peerId) = _sessionManager.CloseSessionForConnection(Context.ConnectionId);
        if (!string.IsNullOrEmpty(peerId))
        {
            await Clients.Client(peerId).SendAsync("SessionCancelled", reason ?? "Session cancelled.");
        }
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var (_, peerId) = _sessionManager.CloseSessionForConnection(Context.ConnectionId);
        if (!string.IsNullOrEmpty(peerId))
        {
            await Clients.Client(peerId).SendAsync("PeerDisconnected", "Peer disconnected.");
        }

        await base.OnDisconnectedAsync(exception);
    }
}
