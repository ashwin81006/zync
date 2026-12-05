using Microsoft.Maui.Controls;
using Zync.Client.ViewModels;

namespace Zync.Client.Views;

public partial class SendPage : ContentPage
{
    private readonly SendViewModel _viewModel;
#if WINDOWS
    private Microsoft.UI.Xaml.UIElement? _nativeRoot;
#endif

    public SendPage(SendViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = viewModel;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _viewModel.ConsumePendingSharedContent();
        _viewModel.TrySubmitPreparedBatch();
    }

    protected override void OnHandlerChanged()
    {
        base.OnHandlerChanged();

#if WINDOWS
        if (_nativeRoot is not null)
            _nativeRoot.KeyDown -= OnWindowsKeyDown;

        _nativeRoot = Handler?.PlatformView as Microsoft.UI.Xaml.UIElement;
        if (_nativeRoot is not null)
            _nativeRoot.KeyDown += OnWindowsKeyDown;
#endif
    }

#if WINDOWS
    private async void OnWindowsKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.V)
        {
            var ctrlState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
            if (ctrlState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                // Avoid intercepting Ctrl+V while typing inside Link/Text Editor
                if (_viewModel.IsLinkOrTextMode)
                    return;

                e.Handled = true;
                await _viewModel.PasteFromClipboardAsync();
            }
        }
    }
#endif

    private async void OnFilesDropped(object? sender, DropEventArgs e)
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

        _viewModel.AddDroppedPaths(filePaths);
#else
        await Task.CompletedTask;
#endif
    }
}
