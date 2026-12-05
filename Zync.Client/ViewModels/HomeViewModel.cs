using System.Windows.Input;
using Zync.Client.Services;
using Zync.Client.Views;
using Zync.Contracts.Enums;
using Zync.Contracts.Models;

namespace Zync.Client.ViewModels;

public class HomeViewModel : BaseViewModel
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".heic", ".heif"
    };

    private const string ThemePreferenceKey = "zync_app_theme";

    private readonly ISharedContentService _sharedContentService;

    public ICommand NavigateToSendFilesCommand { get; }
    public ICommand NavigateToSendImagesCommand { get; }
    public ICommand NavigateToSendTextCommand { get; }
    public ICommand NavigateToReceiveCommand { get; }
    public ICommand CycleThemeCommand { get; }

    public string ThemeButtonText => (Application.Current?.UserAppTheme ?? AppTheme.Unspecified) switch
    {
        AppTheme.Light => "☀ Light",
        AppTheme.Dark => "🌙 Dark",
        _ => "◐ Auto"
    };

    public HomeViewModel(ISharedContentService sharedContentService)
    {
        _sharedContentService = sharedContentService;
        _sharedContentService.SharedContentReceived += OnSharedContentReceived;

        NavigateToSendFilesCommand = new Command(async () => await Shell.Current.GoToAsync($"{nameof(SendPage)}?mode=file"));
        NavigateToSendImagesCommand = new Command(async () => await Shell.Current.GoToAsync($"{nameof(SendPage)}?mode=image"));
        NavigateToSendTextCommand = new Command(async () => await Shell.Current.GoToAsync($"{nameof(SendPage)}?mode=text"));
        NavigateToReceiveCommand = new Command(async () => await Shell.Current.GoToAsync(nameof(ReceivePage)));
        CycleThemeCommand = new Command(CycleTheme);
    }

    private void CycleTheme()
    {
        if (Application.Current is null)
            return;

        var nextTheme = Application.Current.UserAppTheme switch
        {
            AppTheme.Unspecified => AppTheme.Light,
            AppTheme.Light => AppTheme.Dark,
            _ => AppTheme.Unspecified
        };

        Application.Current.UserAppTheme = nextTheme;
        Preferences.Default.Set(ThemePreferenceKey, nextTheme switch
        {
            AppTheme.Light => "light",
            AppTheme.Dark => "dark",
            _ => "system"
        });
        OnPropertyChanged(nameof(ThemeButtonText));
    }

    public async Task CheckPendingShareAsync()
    {
        var pending = _sharedContentService.PeekPending();
        if (pending is not null)
            await NavigateToSharedAsync(pending.BatchType);
    }

    public void QueueDroppedFiles(IEnumerable<string> paths)
    {
        var items = new List<TransferItem>();
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                continue;

            var ext = Path.GetExtension(path);
            bool isImage = ImageExtensions.Contains(ext);
            var info = new FileInfo(path);
            items.Add(TransferItem.FromFile(info.Name, ext, path, info.Length, isImage));
        }

        if (items.Count == 0)
            return;

        bool allImages = items.All(i => i.Type == TransferItemType.Image);
        var batchType = allImages ? TransferBatchType.Image : TransferBatchType.File;

        if (!allImages)
        {
            // Normalize to File items when mixed in a File batch
            items = items.Select(i => i.Type == TransferItemType.Image
                ? TransferItem.FromFile(i.FileName, i.Extension, i.FullPath, i.SizeBytes, isImage: false)
                : i).ToList();
        }

        _sharedContentService.SetPending(batchType, items);
    }

    private void OnSharedContentReceived(object? sender, SharedBatchPayload payload)
    {
        MainThread.BeginInvokeOnMainThread(async () => await NavigateToSharedAsync(payload.BatchType));
    }

    private static async Task NavigateToSharedAsync(TransferBatchType batchType)
    {
        string mode = batchType switch
        {
            TransferBatchType.Image => "image",
            TransferBatchType.LinkOrText => "text",
            _ => "file"
        };

        await Shell.Current.GoToAsync($"{nameof(SendPage)}?mode={mode}");
    }
}
