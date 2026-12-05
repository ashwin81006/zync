using Zync.Contracts.Enums;
using Zync.Contracts.Models;

namespace Zync.Client.Services;

public interface ISessionService
{
    TransferSession CurrentSession { get; }
    event EventHandler<TransferSession>? SessionChanged;

    TransferSession CreateReceiverSession(string serverUrl, string sessionId, string sessionToken);
    TransferSession JoinAsSender(string sessionId, string sessionToken);
    void MarkConnectionEstablished();

    void SubmitBatch(TransferBatch batch);
    void ApproveBatch();
    void TransitionTo(SessionState nextState, string? reason = null);
    void CompleteAndCloseSession();
    void CancelSession(string? reason = null);
    void ResetToIdle();
}
