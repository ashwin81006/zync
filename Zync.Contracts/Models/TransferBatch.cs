using Zync.Contracts.Enums;

namespace Zync.Contracts.Models;

public class TransferBatch
{
    public Guid BatchId { get; init; } = Guid.NewGuid();
    public TransferBatchType BatchType { get; init; }
    public IReadOnlyList<TransferItem> Items { get; init; } = Array.Empty<TransferItem>();
    public int ItemCount => Items.Count;
    public long TotalSizeBytes => Items.Sum(i => i.SizeBytes);
    public string FormattedTotalSize => TransferItem.FormatBytes(TotalSizeBytes);
    public bool IsEmpty => Items.Count == 0;

    public static TransferBatch Create(TransferBatchType batchType, IEnumerable<TransferItem> items)
    {
        var list = items.ToList();
        if (list.Count == 0)
            throw new InvalidOperationException("Cannot create an empty transfer batch.");

        foreach (var item in list)
        {
            bool valid = batchType switch
            {
                TransferBatchType.File => item.Type == TransferItemType.File,
                TransferBatchType.Image => item.Type == TransferItemType.Image,
                TransferBatchType.LinkOrText => item.Type is TransferItemType.Link or TransferItemType.Text,
                _ => false
            };

            if (!valid)
                throw new InvalidOperationException($"Item type '{item.Type}' is not valid for a '{batchType}' batch.");
        }

        return new TransferBatch
        {
            BatchType = batchType,
            Items = list
        };
    }
}
