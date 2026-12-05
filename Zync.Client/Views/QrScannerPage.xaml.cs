using ZXing.Net.Maui;
using Zync.Client.ViewModels;
#if WINDOWS
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;
#endif

namespace Zync.Client.Views;

public partial class QrScannerPage : ContentPage
{
    private readonly QrScannerViewModel _viewModel;
    private bool _isHandlingScan;

#if WINDOWS
    private MediaCapture? _mediaCapture;
    private MediaFrameReader? _frameReader;
    private long _lastPreviewTicks;
    private int _isProcessingFrame;
    private readonly ZXing.BarcodeReaderGeneric _windowsQrReader = new()
    {
        AutoRotate = true,
        Options = new ZXing.Common.DecodingOptions
        {
            PossibleFormats = [ZXing.BarcodeFormat.QR_CODE],
            TryHarder = true
        }
    };
#endif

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

#if WINDOWS
        if (_viewModel.IsWindowsCameraActive)
            await StartWindowsCameraAsync();
#endif
    }

    protected override async void OnDisappearing()
    {
        base.OnDisappearing();
        _viewModel.IsMobileCameraActive = false;
        _viewModel.IsWindowsCameraActive = false;

#if WINDOWS
        await StopWindowsCameraAsync();
#endif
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

#if WINDOWS
    private async Task StartWindowsCameraAsync()
    {
        try
        {
            var groups = await MediaFrameSourceGroup.FindAllAsync();
            MediaFrameSourceGroup? selectedGroup = null;
            MediaFrameSourceInfo? colorInfo = null;

            foreach (var group in groups)
            {
                colorInfo = group.SourceInfos.FirstOrDefault(s => s.SourceKind == MediaFrameSourceKind.Color);
                if (colorInfo is not null)
                {
                    selectedGroup = group;
                    break;
                }
            }

            if (selectedGroup is null || colorInfo is null)
            {
                _viewModel.SetWindowsCameraUnavailable("No webcam was found on this PC.");
                return;
            }

            _mediaCapture = new MediaCapture();
            await _mediaCapture.InitializeAsync(new MediaCaptureInitializationSettings
            {
                SourceGroup = selectedGroup,
                SharingMode = MediaCaptureSharingMode.SharedReadOnly,
                MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                StreamingCaptureMode = StreamingCaptureMode.Video
            });

            var frameSource = _mediaCapture.FrameSources[colorInfo.Id];
            _frameReader = await _mediaCapture.CreateFrameReaderAsync(frameSource, MediaEncodingSubtypes.Bgra8);
            _frameReader.FrameArrived += OnWindowsFrameArrived;
            await _frameReader.StartAsync();
        }
        catch (Exception ex)
        {
            _viewModel.SetWindowsCameraUnavailable($"Could not start webcam: {ex.Message}");
            await StopWindowsCameraAsync();
        }
    }

    private async Task StopWindowsCameraAsync()
    {
        if (_frameReader is not null)
        {
            _frameReader.FrameArrived -= OnWindowsFrameArrived;
            await _frameReader.StopAsync();
            _frameReader.Dispose();
            _frameReader = null;
        }

        if (_mediaCapture is not null)
        {
            _mediaCapture.Dispose();
            _mediaCapture = null;
        }
    }

    private async void OnWindowsFrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        if (_isHandlingScan || Interlocked.Exchange(ref _isProcessingFrame, 1) == 1)
            return;

        try
        {
            using var frame = sender.TryAcquireLatestFrame();
            var softwareBitmap = frame?.VideoMediaFrame?.SoftwareBitmap;
            if (softwareBitmap is null)
                return;

            SoftwareBitmap? bgraBitmap = null;
            try
            {
                bgraBitmap = softwareBitmap.BitmapPixelFormat == BitmapPixelFormat.Bgra8 &&
                             softwareBitmap.BitmapAlphaMode == BitmapAlphaMode.Premultiplied
                    ? softwareBitmap
                    : SoftwareBitmap.Convert(softwareBitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);

                int width = bgraBitmap.PixelWidth;
                int height = bgraBitmap.PixelHeight;
                var pixelBytes = new byte[width * height * 4];
                bgraBitmap.CopyToBuffer(pixelBytes.AsBuffer());

                // Decode QR from frame
                var luminance = new ZXing.RGBLuminanceSource(pixelBytes, width, height, ZXing.RGBLuminanceSource.BitmapFormat.BGRA32);
                var qrResult = _windowsQrReader.Decode(luminance);

                if (qrResult is not null && !string.IsNullOrWhiteSpace(qrResult.Text))
                {
                    _isHandlingScan = true;
                    var text = qrResult.Text;
                    MainThread.BeginInvokeOnMainThread(async () =>
                    {
                        var paired = await _viewModel.ProcessScannedPayloadAsync(text);
                        if (!paired)
                            _isHandlingScan = false;
                    });
                    return;
                }

                // Update live preview at ~10 fps
                long nowTicks = Environment.TickCount64;
                if (nowTicks - _lastPreviewTicks >= 100)
                {
                    _lastPreviewTicks = nowTicks;
                    using var ras = new InMemoryRandomAccessStream();
                    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.BmpEncoderId, ras);
                    encoder.SetSoftwareBitmap(bgraBitmap);
                    await encoder.FlushAsync();

                    var bmpBytes = new byte[ras.Size];
                    ras.Seek(0);
                    await ras.ReadAsync(bmpBytes.AsBuffer(), (uint)ras.Size, InputStreamOptions.None);

                    MainThread.BeginInvokeOnMainThread(() =>
                    {
                        if (!_isHandlingScan)
                            WindowsCameraPreview.Source = ImageSource.FromStream(() => new MemoryStream(bmpBytes));
                    });
                }
            }
            finally
            {
                if (bgraBitmap is not null && !ReferenceEquals(bgraBitmap, softwareBitmap))
                    bgraBitmap.Dispose();
            }
        }
        catch
        {
            // Ignore transient frame read errors
        }
        finally
        {
            Interlocked.Exchange(ref _isProcessingFrame, 0);
        }
    }
#endif
}
