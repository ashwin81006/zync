namespace Zync.Contracts.Models;

public class QrSessionPayload
{
    public const int CurrentVersion = 1;

    public int Version { get; init; } = CurrentVersion;
    public string ServerUrl { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public string SessionToken { get; init; } = string.Empty;
}
