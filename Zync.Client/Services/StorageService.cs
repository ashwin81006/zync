using Zync.Contracts.Enums;
using Zync.Contracts.Models;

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

    public string GetResumeTempPath(string rawFileName, long totalSizeBytes)
    {
        var resumeDir = Path.Combine(FileSystem.CacheDirectory, "zync-resume");
        Directory.CreateDirectory(resumeDir);

        var safeName = SanitizeFileName(rawFileName);
        var keyBytes = System.Text.Encoding.UTF8.GetBytes($"{safeName}|{totalSizeBytes}");
        var hashKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(keyBytes))[..16];
        return Path.Combine(resumeDir, $"{hashKey}.part");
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

    public async Task<string?> SaveItemsToChosenFolderAsync(IEnumerable<ReceivedItemResult> items)
    {
        var fileItems = items
            .Where(i => !string.IsNullOrWhiteSpace(i.SavedFilePath) && File.Exists(i.SavedFilePath))
            .ToList();

        if (fileItems.Count == 0)
            return null;

#if WINDOWS
        var picker = new Windows.Storage.Pickers.FolderPicker();
        picker.FileTypeFilter.Add("*");

        var mauiWindow = Application.Current?.Windows.FirstOrDefault()?.Handler?.PlatformView as Microsoft.UI.Xaml.Window;
        if (mauiWindow is not null)
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(mauiWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        }

        var folder = await picker.PickSingleFolderAsync();
        if (folder is null || string.IsNullOrWhiteSpace(folder.Path))
            return null;

        foreach (var item in fileItems)
        {
            var fileName = SanitizeFileName(Path.GetFileName(item.SavedFilePath!));
            var destination = GetUniquePath(folder.Path, fileName);
            File.Copy(item.SavedFilePath!, destination, overwrite: false);
        }

        return folder.Path;
#else
        var shareFiles = fileItems
            .Select(i => new ShareFile(i.SavedFilePath!))
            .ToList();

        await Share.Default.RequestAsync(new ShareMultipleFilesRequest
        {
            Title = "Save received files",
            Files = shareFiles
        });

        return "Shared / exported";
#endif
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
