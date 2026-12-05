using Zync.Contracts.Models;

namespace Zync.Client.Services;

public interface IFileSelectionService
{
    Task<IReadOnlyList<TransferItem>> PickFilesAsync();
    Task<IReadOnlyList<TransferItem>> PickImagesAsync();
}
