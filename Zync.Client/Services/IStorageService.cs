using Zync.Contracts.Enums;

namespace Zync.Client.Services;

public interface IStorageService
{
    string SanitizeFileName(string rawFileName);
    string CreateTempFilePath();
    string MoveTempToReceivedFolder(string tempFilePath, string rawFileName, TransferItemType type);
    void DeleteIfExists(string? path);
}
