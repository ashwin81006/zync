using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Zync.Contracts.Enums;
using Zync.Contracts.Models;

namespace Zync.Server.Services;

public class ServerSession
{
    public string SessionId { get; init; } = string.Empty;
    public string SessionToken { get; set; } = string.Empty;
    public string ReceiverConnectionId { get; init; } = string.Empty;
    public string? SenderConnectionId { get; set; }
    public SessionState State { get; set; } = SessionState.WaitingForScan;
    public bool IsQrConsumed { get; set; }
    public BatchMetadataDto? PendingBatch { get; set; }
    public object SyncLock { get; } = new();
}

public class ServerSessionManager
{
    private readonly ConcurrentDictionary<string, ServerSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _connectionToSession = new(StringComparer.Ordinal);

    public ServerSession CreateSession(string receiverConnectionId)
    {
        // Clean up any stale session held by this connection
        RemoveConnection(receiverConnectionId);

        var sessionId = Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        var token = GenerateSecureToken();

        var session = new ServerSession
        {
            SessionId = sessionId,
            SessionToken = token,
            ReceiverConnectionId = receiverConnectionId,
            State = SessionState.WaitingForScan,
            IsQrConsumed = false
        };

        _sessions[sessionId] = session;
        _connectionToSession[receiverConnectionId] = sessionId;
        return session;
    }

    public (bool Success, ServerSession? Session, string? Error) JoinSession(string sessionId, string sessionToken, string senderConnectionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(sessionToken))
            return (false, null, "Session ID and token are required.");

        if (!_sessions.TryGetValue(sessionId.Trim(), out var session))
            return (false, null, "Session not found or already closed.");

        lock (session.SyncLock)
        {
            if (session.IsQrConsumed || session.State != SessionState.WaitingForScan)
                return (false, null, "This QR code has already been used.");

            if (session.ReceiverConnectionId == senderConnectionId)
                return (false, null, "A device cannot pair with its own receiving session.");

            if (!ConstantTimeEquals(session.SessionToken, sessionToken.Trim()))
                return (false, null, "Invalid session credentials.");

            // Invalidate QR token immediately once paired
            session.IsQrConsumed = true;
            session.SessionToken = string.Empty;
            session.SenderConnectionId = senderConnectionId;
            session.State = SessionState.Paired;

            _connectionToSession[senderConnectionId] = session.SessionId;
            return (true, session, null);
        }
    }

    public (bool Success, ServerSession? Session, string? Error) SubmitBatch(string senderConnectionId, BatchMetadataDto batch)
    {
        if (!_connectionToSession.TryGetValue(senderConnectionId, out var sessionId) ||
            !_sessions.TryGetValue(sessionId, out var session))
        {
            return (false, null, "Active session not found.");
        }

        lock (session.SyncLock)
        {
            if (session.SenderConnectionId != senderConnectionId)
                return (false, null, "Only the paired sender can submit a batch.");

            if (session.State != SessionState.Paired || session.PendingBatch is not null)
                return (false, null, "A batch has already been submitted for this session.");

            if (batch.ItemCount <= 0 || batch.Items.Count == 0)
                return (false, null, "Cannot submit an empty batch.");

            session.PendingBatch = batch;
            session.State = SessionState.AwaitingApproval;
            return (true, session, null);
        }
    }

    public (bool Success, ServerSession? Session, string? Error) ApproveBatch(string receiverConnectionId)
    {
        if (!_connectionToSession.TryGetValue(receiverConnectionId, out var sessionId) ||
            !_sessions.TryGetValue(sessionId, out var session))
        {
            return (false, null, "Active session not found.");
        }

        lock (session.SyncLock)
        {
            if (session.ReceiverConnectionId != receiverConnectionId)
                return (false, null, "Only the receiver can approve the batch.");

            if (session.State != SessionState.AwaitingApproval)
                return (false, null, $"Cannot approve batch in state '{session.State}'.");

            session.State = SessionState.Approved;
            return (true, session, null);
        }
    }

    public (ServerSession? Session, string? PeerConnectionId) CloseSessionForConnection(string connectionId)
    {
        if (!_connectionToSession.TryRemove(connectionId, out var sessionId))
            return (null, null);

        if (!_sessions.TryRemove(sessionId, out var session))
            return (null, null);

        lock (session.SyncLock)
        {
            session.IsQrConsumed = true;
            session.SessionToken = string.Empty;
            session.State = SessionState.Disconnected;

            string? peerId = connectionId == session.ReceiverConnectionId
                ? session.SenderConnectionId
                : session.ReceiverConnectionId;

            if (!string.IsNullOrEmpty(peerId))
                _connectionToSession.TryRemove(peerId, out _);

            return (session, peerId);
        }
    }

    private void RemoveConnection(string connectionId)
    {
        CloseSessionForConnection(connectionId);
    }

    private static bool ConstantTimeEquals(string a, string b)
    {
        var aBytes = Encoding.UTF8.GetBytes(a);
        var bBytes = Encoding.UTF8.GetBytes(b);
        return aBytes.Length == bBytes.Length && CryptographicOperations.FixedTimeEquals(aBytes, bBytes);
    }

    private static string GenerateSecureToken()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }
}
