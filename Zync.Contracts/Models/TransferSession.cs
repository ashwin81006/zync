using Zync.Contracts.Enums;

namespace Zync.Contracts.Models;

public class TransferSession
{
    public string ServerUrl { get; set; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public string SessionToken { get; set; } = string.Empty;
    public SessionRole Role { get; set; } = SessionRole.None;
    public SessionState State { get; set; } = SessionState.Idle;
    public DateTimeOffset CreatedAtUtc { get; init; }
    public bool IsQrConsumed { get; set; }
    public TransferBatch? ActiveBatch { get; set; }
    public string? FailureReason { get; set; }

    public bool IsQrValid => Role == SessionRole.Receiver
        && State == SessionState.WaitingForScan
        && !IsQrConsumed
        && !string.IsNullOrWhiteSpace(SessionToken);

    public bool IsActive => State is not SessionState.Idle
        and not SessionState.Completed
        and not SessionState.Failed
        and not SessionState.Cancelled
        and not SessionState.Disconnected;

    public bool IsTerminal => State is SessionState.Completed
        or SessionState.Failed
        or SessionState.Cancelled
        or SessionState.Disconnected;

    public static TransferSession CreateIdle() => new()
    {
        Role = SessionRole.None,
        State = SessionState.Idle
    };
}
