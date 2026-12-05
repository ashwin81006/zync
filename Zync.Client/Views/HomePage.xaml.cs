using Microsoft.Maui.Controls;
using Zync.Client.ViewModels;

namespace Zync.Client.Views;

public partial class HomePage : ContentPage
{
    private readonly HomeViewModel _viewModel;

    public HomePage(HomeViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await _viewModel.CheckPendingShareAsync();
    }

    private async void OnHomeFilesDropped(object? sender, DropEventArgs e)
    {
#if WINDOWS
        var dragArgs = e.PlatformArgs?.DragEventArgs;
        if (dragArgs?.DataView is null || !dragArgs.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
            return;

        var storageItems = await dragArgs.DataView.GetStorageItemsAsync();
        var filePaths = storageItems
            .OfType<Windows.Storage.StorageFile>()
            .Select(f => f.Path)
            .Where(p => !string.IsNullOrWhiteSpace(p));

        _viewModel.QueueDroppedFiles(filePaths);
#else
        await Task.CompletedTask;
#endif
    }
}
