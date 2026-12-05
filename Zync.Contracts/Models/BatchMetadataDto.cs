using Zync.Contracts.Enums;

namespace Zync.Contracts.Models;

public class TransferItemMetadataDto
{
    public Guid Id { get; init; }
    public TransferItemType Type { get; init; }
    public string DisplayTitle { get; init; } = string.Empty;
    public string DisplaySubtitle { get; init; } = string.Empty;
    public string BadgeLabel { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public string FileName { get; init; } = string.Empty;
    public string Extension { get; init; } = string.Empty;
    public string TextContent { get; init; } = string.Empty;
}

public class BatchMetadataDto
{
    public Guid BatchId { get; init; }
    public string SenderDeviceName { get; init; } = string.Empty;
    public TransferBatchType BatchType { get; init; }
    public int ItemCount { get; init; }
    public long TotalSizeBytes { get; init; }
    public string FormattedTotalSize { get; init; } = string.Empty;
    public List<TransferItemMetadataDto> Items { get; init; } = new();

    public static BatchMetadataDto FromBatch(TransferBatch batch, string senderDeviceName = "") => new()
    {
        BatchId = batch.BatchId,
        SenderDeviceName = senderDeviceName,
        BatchType = batch.BatchType,
        ItemCount = batch.ItemCount,
        TotalSizeBytes = batch.TotalSizeBytes,
        FormattedTotalSize = batch.FormattedTotalSize,
        Items = batch.Items.Select(i => new TransferItemMetadataDto
        {
            Id = i.Id,
            Type = i.Type,
            DisplayTitle = i.DisplayTitle,
            DisplaySubtitle = i.DisplaySubtitle,
            BadgeLabel = i.BadgeLabel,
            SizeBytes = i.SizeBytes,
            FileName = i.FileName,
            Extension = i.Extension,
            TextContent = i.Type is TransferItemType.Link or TransferItemType.Text ? i.TextContent : string.Empty
        }).ToList()
    };
}
