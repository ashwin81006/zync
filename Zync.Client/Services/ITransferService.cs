using Zync.Contracts.Models;

namespace Zync.Client.Services;

public interface ITransferService
{
    Task SendBatchAsync(
        string serverUrl,
        string sessionId,
        string transferSecret,
        TransferBatch batch,
        IProgress<TransferProgressDto>? progress = null,
        CancellationToken cancellationToken = default);

    Task<ReceivedItemResult> ReceiveItemAsync(
        string serverUrl,
        string sessionId,
        string transferSecret,
        TransferItemMetadataDto metadata,
        UploadedItemDto uploaded,
        IProgress<long>? bytesProgress = null,
        CancellationToken cancellationToken = default);
}
