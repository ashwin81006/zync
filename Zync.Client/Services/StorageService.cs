using Zync.Contracts.Enums;

namespace Zync.Client.Services;

public class StorageService : IStorageService
{
    public string SanitizeFileName(string rawFileName)
    {
        var nameOnly = Path.GetFileName(rawFileName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(nameOnly))
            return $"zync_file_{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";

        var invalidChars = Path.GetInvalidFileNameChars();
        var sanitized = new string(nameOnly.Select(c => invalidChars.Contains(c) ? '_' : c).ToArray());

        if (sanitized is "." or "..")
            return $"zync_file_{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";

        return sanitized;
    }

    public string CreateTempFilePath()
    {
        var tempDir = Path.Combine(FileSystem.CacheDirectory, "zync-temp");
        Directory.CreateDirectory(tempDir);
        return Path.Combine(tempDir, $"{Guid.NewGuid():N}.tmp");
    }

    public string MoveTempToReceivedFolder(string tempFilePath, string rawFileName, TransferItemType type)
    {
        var targetDir = GetReceivedDirectory(type);
        Directory.CreateDirectory(targetDir);

        var safeName = SanitizeFileName(rawFileName);
        var destination = GetUniquePath(targetDir, safeName);

        File.Move(tempFilePath, destination);
        return destination;
    }

    public void DeleteIfExists(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    private static string GetReceivedDirectory(TransferItemType type)
    {
#if WINDOWS || MACCATALYST
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            var baseFolder = type == TransferItemType.Image
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Zync")
                : Path.Combine(userProfile, "Downloads", "Zync");
            return baseFolder;
        }
#endif
        return Path.Combine(FileSystem.AppDataDirectory, "ZyncReceived");
    }

    private static string GetUniquePath(string directory, string fileName)
    {
        var candidate = Path.Combine(directory, fileName);
        if (!File.Exists(candidate))
            return candidate;

        var name = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        int index = 1;

        while (File.Exists(candidate))
        {
            candidate = Path.Combine(directory, $"{name} ({index}){ext}");
            index++;
        }

        return candidate;
    }
}
