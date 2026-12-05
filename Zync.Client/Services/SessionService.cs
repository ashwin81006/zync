using Zync.Contracts.Enums;
using Zync.Contracts.Models;

namespace Zync.Client.Services;

public class SessionService : ISessionService
{
    private static readonly Dictionary<SessionState, SessionState[]> AllowedTransitions = new()
    {
        [SessionState.Idle] = [SessionState.CreatingSession, SessionState.Connecting],
        [SessionState.CreatingSession] = [SessionState.WaitingForScan, SessionState.Failed, SessionState.Cancelled],
        [SessionState.WaitingForScan] = [SessionState.Paired, SessionState.Failed, SessionState.Cancelled],
        [SessionState.Connecting] = [SessionState.Paired, SessionState.Failed, SessionState.Cancelled],
        [SessionState.Paired] = [SessionState.AwaitingApproval, SessionState.Failed, SessionState.Cancelled],
        [SessionState.AwaitingApproval] = [SessionState.Approved, SessionState.Failed, SessionState.Cancelled],
        [SessionState.Approved] = [SessionState.Transferring, SessionState.Failed, SessionState.Cancelled],
        [SessionState.Transferring] = [SessionState.Verifying, SessionState.Completed, SessionState.Failed, SessionState.Cancelled],
        [SessionState.Verifying] = [SessionState.Completed, SessionState.Failed, SessionState.Cancelled],
        [SessionState.Completed] = [SessionState.Disconnected, SessionState.Idle],
        [SessionState.Failed] = [SessionState.Disconnected, SessionState.Idle],
        [SessionState.Cancelled] = [SessionState.Disconnected, SessionState.Idle],
        [SessionState.Disconnected] = [SessionState.Idle]
    };

    private readonly object _syncLock = new();
    private TransferSession _currentSession = TransferSession.CreateIdle();

    public TransferSession CurrentSession
    {
        get
        {
            lock (_syncLock)
                return _currentSession;
        }
    }

    public event EventHandler<TransferSession>? SessionChanged;

    public TransferSession CreateReceiverSession(string serverUrl, string sessionId, string sessionToken)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("Session ID is required.", nameof(sessionId));
        if (string.IsNullOrWhiteSpace(sessionToken))
            throw new ArgumentException("Session token is required.", nameof(sessionToken));

        TransferSession snapshot;
        lock (_syncLock)
        {
            if (_currentSession.State != SessionState.Idle)
                throw new InvalidOperationException($"Cannot create a session while in state '{_currentSession.State}'.");

            _currentSession = new TransferSession
            {
                ServerUrl = serverUrl.TrimEnd('/'),
                SessionId = sessionId.Trim(),
                SessionToken = sessionToken.Trim(),
                Role = SessionRole.Receiver,
                State = SessionState.CreatingSession,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                IsQrConsumed = false
            };

            TransitionInternal(SessionState.WaitingForScan);
            snapshot = _currentSession;
        }

        SessionChanged?.Invoke(this, snapshot);
        return snapshot;
    }

    public TransferSession JoinAsSender(string sessionId, string sessionToken)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("Session ID is required.", nameof(sessionId));
        if (string.IsNullOrWhiteSpace(sessionToken))
            throw new ArgumentException("Session token is required.", nameof(sessionToken));

        TransferSession snapshot;
        lock (_syncLock)
        {
            if (_currentSession.State != SessionState.Idle)
                throw new InvalidOperationException($"Cannot join a session while in state '{_currentSession.State}'.");

            _currentSession = new TransferSession
            {
                SessionId = sessionId.Trim(),
                SessionToken = sessionToken.Trim(),
                Role = SessionRole.Sender,
                State = SessionState.Connecting,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                IsQrConsumed = true
            };

            TransitionInternal(SessionState.Paired);
            snapshot = _currentSession;
        }

        SessionChanged?.Invoke(this, snapshot);
        return snapshot;
    }

    public void MarkConnectionEstablished()
    {
        TransferSession snapshot;
        lock (_syncLock)
        {
            if (_currentSession.Role != SessionRole.Receiver)
                throw new InvalidOperationException("Only the Receiver marks a WaitingForScan session as paired.");
            if (_currentSession.IsQrConsumed)
                throw new InvalidOperationException("This QR code has already been scanned and invalidated.");

            _currentSession.IsQrConsumed = true;
            _currentSession.SessionToken = string.Empty;
            TransitionInternal(SessionState.Paired);
            snapshot = _currentSession;
        }

        SessionChanged?.Invoke(this, snapshot);
    }

    public void SubmitBatch(TransferBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);

        TransferSession snapshot;
        lock (_syncLock)
        {
            if (_currentSession.Role != SessionRole.Sender)
                throw new InvalidOperationException("Only the Sender role can submit a transfer batch.");
            if (_currentSession.ActiveBatch is not null)
                throw new InvalidOperationException("Only one batch is permitted per transfer session.");
            if (batch.IsEmpty)
                throw new InvalidOperationException("Cannot submit an empty batch.");

            _currentSession.ActiveBatch = batch;
            TransitionInternal(SessionState.AwaitingApproval);
            snapshot = _currentSession;
        }

        SessionChanged?.Invoke(this, snapshot);
    }

    public void ApproveBatch()
    {
        TransferSession snapshot;
        lock (_syncLock)
        {
            if (_currentSession.Role != SessionRole.Receiver)
                throw new InvalidOperationException("Only the Receiver role can approve an incoming batch.");

            TransitionInternal(SessionState.Approved);
            snapshot = _currentSession;
        }

        SessionChanged?.Invoke(this, snapshot);
    }

    public void TransitionTo(SessionState nextState, string? reason = null)
    {
        TransferSession snapshot;
        lock (_syncLock)
        {
            if (!string.IsNullOrWhiteSpace(reason))
                _currentSession.FailureReason = reason;

            TransitionInternal(nextState);
            snapshot = _currentSession;
        }

        SessionChanged?.Invoke(this, snapshot);
    }

    public void CompleteAndCloseSession()
    {
        TransferSession snapshot;
        lock (_syncLock)
        {
            if (_currentSession.State is SessionState.Transferring or SessionState.Verifying)
                TransitionInternal(SessionState.Completed);

            if (_currentSession.State == SessionState.Completed)
                TransitionInternal(SessionState.Disconnected);

            _currentSession.IsQrConsumed = true;
            _currentSession.SessionToken = string.Empty;
            _currentSession.ActiveBatch = null;
            snapshot = _currentSession;
        }

        SessionChanged?.Invoke(this, snapshot);
    }

    public void CancelSession(string? reason = null)
    {
        TransferSession snapshot;
        lock (_syncLock)
        {
            if (_currentSession.State == SessionState.Idle)
                return;

            _currentSession.FailureReason = string.IsNullOrWhiteSpace(reason) ? "Cancelled by user." : reason;
            _currentSession.IsQrConsumed = true;
            _currentSession.SessionToken = string.Empty;

            if (!_currentSession.IsTerminal)
                TransitionInternal(SessionState.Cancelled);

            snapshot = _currentSession;
        }

        SessionChanged?.Invoke(this, snapshot);
    }

    public void ResetToIdle()
    {
        TransferSession snapshot;
        lock (_syncLock)
        {
            if (_currentSession.State == SessionState.Idle)
                return;

            if (_currentSession.IsActive)
                throw new InvalidOperationException($"Cannot reset an active session in state '{_currentSession.State}'. Cancel or complete it first.");

            _currentSession = TransferSession.CreateIdle();
            snapshot = _currentSession;
        }

        SessionChanged?.Invoke(this, snapshot);
    }

    private void TransitionInternal(SessionState nextState)
    {
        var current = _currentSession.State;

        if (current == nextState)
            throw new InvalidOperationException($"Duplicate transition to state '{nextState}' is not allowed.");

        if (!AllowedTransitions.TryGetValue(current, out var allowed) || !allowed.Contains(nextState))
            throw new InvalidOperationException($"Invalid session transition from '{current}' to '{nextState}'.");

        _currentSession.State = nextState;
    }
}
