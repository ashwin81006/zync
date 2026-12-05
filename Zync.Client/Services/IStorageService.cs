using Zync.Contracts.Enums;
using Zync.Contracts.Models;

namespace Zync.Client.Services;

public interface IStorageService
{
    string SanitizeFileName(string rawFileName);
    string CreateTempFilePath();
    string MoveTempToReceivedFolder(string tempFilePath, string rawFileName, TransferItemType type);
    Task<string?> SaveItemsToChosenFolderAsync(IEnumerable<ReceivedItemResult> items);
    void DeleteIfExists(string? path);
}
