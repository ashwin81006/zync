namespace Zync.Contracts.Enums;

public enum SessionState
{
    Idle = 0,
    CreatingSession = 1,
    WaitingForScan = 2,
    Connecting = 3,
    Paired = 4,
    AwaitingApproval = 5,
    Approved = 6,
    Transferring = 7,
    Verifying = 8,
    Completed = 9,
    Failed = 10,
    Cancelled = 11,
    Disconnected = 12
}
