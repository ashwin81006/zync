using ZXing.Net.Maui;
using Zync.Client.ViewModels;

namespace Zync.Client.Views;

public partial class QrScannerPage : ContentPage
{
    private readonly QrScannerViewModel _viewModel;
    private bool _isHandlingScan;

    public QrScannerPage(QrScannerViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        BindingContext = viewModel;

        BarcodeReader.Options = new BarcodeReaderOptions
        {
            Formats = BarcodeFormat.QrCode,
            AutoRotate = true,
            Multiple = false
        };
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _isHandlingScan = false;
        await _viewModel.InitializeCameraAsync();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _viewModel.IsCameraActive = false;
    }

    private void OnBarcodesDetected(object? sender, BarcodeDetectionEventArgs e)
    {
        if (_isHandlingScan)
            return;

        var first = e.Results?.FirstOrDefault();
        if (first is null || string.IsNullOrWhiteSpace(first.Value))
            return;

        _isHandlingScan = true;
        MainThread.BeginInvokeOnMainThread(async () =>
        {
            var paired = await _viewModel.ProcessScannedPayloadAsync(first.Value);
            if (!paired)
                _isHandlingScan = false;
        });
    }
}
