using Zync.Contracts.Enums;

namespace Zync.Contracts.Models;

public record TransferApprovedDto(string SessionId, string TransferSecret);

public record UploadedItemDto(Guid ItemId, string Sha256Hex, long SizeBytes);

public record TransferProgressDto(
    int CurrentItemIndex,
    int TotalItems,
    string CurrentItemName,
    long BytesTransferred,
    long TotalBytes)
{
    public double ProgressFraction => TotalBytes <= 0 ? 0 : Math.Clamp((double)BytesTransferred / TotalBytes, 0, 1);
    public int ProgressPercent => (int)Math.Round(ProgressFraction * 100);
}

public record ReceivedItemResult(
    Guid ItemId,
    TransferItemType Type,
    string DisplayTitle,
    string DisplaySubtitle,
    string BadgeLabel,
    string? SavedFilePath,
    string? TextContent)
{
    public bool HasTextContent => !string.IsNullOrWhiteSpace(TextContent);
    public bool CanOpen => Type == TransferItemType.Link || !string.IsNullOrWhiteSpace(SavedFilePath);
}
