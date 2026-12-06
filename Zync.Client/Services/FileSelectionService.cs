using Zync.Contracts.Models;

namespace Zync.Client.Services;

public class FileSelectionService : IFileSelectionService
{
    public Task<IReadOnlyList<TransferItem>> PickFilesAsync()
        => PickInternalAsync(options: null, isImage: false);

    public Task<IReadOnlyList<TransferItem>> PickImagesAsync()
    {
        var options = new PickOptions
        {
            PickerTitle = "Select images",
            FileTypes = FilePickerFileType.Images
        };
        return PickInternalAsync(options, isImage: true);
    }

    private static async Task<IReadOnlyList<TransferItem>> PickInternalAsync(PickOptions? options, bool isImage)
    {
#if ANDROID
        return await MainActivity.PickDocumentsAsync(isImage ? "image/*" : "*/*", isImage);
#else
        var results = options is null
            ? await FilePicker.Default.PickMultipleAsync()
            : await FilePicker.Default.PickMultipleAsync(options);

        if (results is null)
            return Array.Empty<TransferItem>();

        var resultsList = results.Where(r => r is not null).ToList();
        if (resultsList.Count == 0)
            return Array.Empty<TransferItem>();

        return await Task.Run(async () =>
        {
            var items = new List<TransferItem>(resultsList.Count);
            foreach (var result in resultsList)
            {
                long sizeBytes = await GetFileSizeAsync(result!);
                string fileName = result!.FileName;
                string extension = Path.GetExtension(fileName);

                items.Add(TransferItem.FromFile(fileName, extension, result.FullPath, sizeBytes, isImage));
            }
            return (IReadOnlyList<TransferItem>)items;
        });
#endif
    }

    private static async Task<long> GetFileSizeAsync(FileResult result)
    {
        if (!string.IsNullOrWhiteSpace(result.FullPath) && File.Exists(result.FullPath))
        {
            return new FileInfo(result.FullPath).Length;
        }

        await using var stream = await result.OpenReadAsync();
        return stream.CanSeek ? stream.Length : 0;
    }
}
