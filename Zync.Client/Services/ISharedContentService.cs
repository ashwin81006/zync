using Zync.Contracts.Enums;
using Zync.Contracts.Models;

namespace Zync.Client.Services;

public record SharedBatchPayload(TransferBatchType BatchType, IReadOnlyList<TransferItem> Items);

public interface ISharedContentService
{
    event EventHandler<SharedBatchPayload>? SharedContentReceived;
    void SetPending(TransferBatchType batchType, IReadOnlyList<TransferItem> items);
    SharedBatchPayload? PeekPending();
    SharedBatchPayload? ConsumePending();
}
