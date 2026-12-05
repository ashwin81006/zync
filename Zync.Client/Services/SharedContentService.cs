using Zync.Contracts.Enums;
using Zync.Contracts.Models;

namespace Zync.Client.Services;

public class SharedContentService : ISharedContentService
{
    private SharedBatchPayload? _pending;
    private readonly object _lock = new();

    public event EventHandler<SharedBatchPayload>? SharedContentReceived;

    public void SetPending(TransferBatchType batchType, IReadOnlyList<TransferItem> items)
    {
        if (items.Count == 0)
            return;

        var payload = new SharedBatchPayload(batchType, items);
        lock (_lock)
            _pending = payload;

        SharedContentReceived?.Invoke(this, payload);
    }

    public SharedBatchPayload? PeekPending()
    {
        lock (_lock)
            return _pending;
    }

    public SharedBatchPayload? ConsumePending()
    {
        lock (_lock)
        {
            var current = _pending;
            _pending = null;
            return current;
        }
    }
}
