using System.Windows.Input;
using Zync.Client.Services;
using Zync.Contracts.Enums;

namespace Zync.Client.ViewModels;

public class QrScannerViewModel : BaseViewModel
{
    private readonly IQrService _qrService;
    private readonly ISessionService _sessionService;
    private readonly IConnectionService _connectionService;

    private bool _isMobileCameraActive;
    private bool _isWindowsCameraActive;
    private bool _hasCameraPermission;
    private string? _errorMessage;
    private string _statusMessage = "Point your camera at the receiver's Zync QR code.";

    public bool IsMobileCameraActive
    {
        get => _isMobileCameraActive;
        set
        {
            if (SetProperty(ref _isMobileCameraActive, value))
                OnPropertyChanged(nameof(ShowCameraUnavailableCard));
        }
    }

    public bool IsWindowsCameraActive
    {
        get => _isWindowsCameraActive;
        set
        {
            if (SetProperty(ref _isWindowsCameraActive, value))
                OnPropertyChanged(nameof(ShowCameraUnavailableCard));
        }
    }

    public bool ShowCameraUnavailableCard => !IsMobileCameraActive && !IsWindowsCameraActive;

    public bool HasCameraPermission
    {
        get => _hasCameraPermission;
        set => SetProperty(ref _hasCameraPermission, value);
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        set
        {
            if (SetProperty(ref _errorMessage, value))
                OnPropertyChanged(nameof(HasErrorMessage));
        }
    }

    public bool HasErrorMessage => !string.IsNullOrWhiteSpace(ErrorMessage);

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    public ICommand CancelCommand { get; }

    public QrScannerViewModel(
        IQrService qrService,
        ISessionService sessionService,
        IConnectionService connectionService)
    {
        _qrService = qrService;
        _sessionService = sessionService;
        _connectionService = connectionService;

        CancelCommand = new Command(async () => await Shell.Current.GoToAsync(".."));
    }

    public async Task InitializeCameraAsync()
    {
        ErrorMessage = null;

#if ANDROID || IOS
        var status = await Permissions.CheckStatusAsync<Permissions.Camera>();
        if (status != PermissionStatus.Granted)
            status = await Permissions.RequestAsync<Permissions.Camera>();

        HasCameraPermission = status == PermissionStatus.Granted;
        IsMobileCameraActive = HasCameraPermission;
        IsWindowsCameraActive = false;

        StatusMessage = HasCameraPermission
            ? "Point your camera at the receiver's Zync QR code."
            : "Camera permission was denied. Enable camera access in settings to scan QR codes.";
#elif WINDOWS
        IsMobileCameraActive = false;
        HasCameraPermission = true;
        IsWindowsCameraActive = true;
        StatusMessage = "Point your laptop webcam at the receiver's Zync QR code.";
#else
        HasCameraPermission = false;
        IsMobileCameraActive = false;
        IsWindowsCameraActive = false;
        StatusMessage = "Camera scanning is not supported on this platform.";
#endif
    }

    public void SetWindowsCameraUnavailable(string reason)
    {
        IsWindowsCameraActive = false;
        HasCameraPermission = false;
        StatusMessage = reason;
    }

    public async Task<bool> ProcessScannedPayloadAsync(string? rawPayload)
    {
        ErrorMessage = null;

        if (_sessionService.CurrentSession.State != SessionState.Idle)
        {
            ErrorMessage = $"A session is already active ({_sessionService.CurrentSession.State}). Duplicate scans are not allowed.";
            return false;
        }

        var result = _qrService.ParseAndValidate(rawPayload);
        if (!result.IsValid || result.Payload is null)
        {
            ErrorMessage = result.ErrorMessage ?? "Invalid QR code.";
            return false;
        }

        try
        {
            IsMobileCameraActive = false;
            IsWindowsCameraActive = false;
            StatusMessage = "QR detected — connecting...";

            await _connectionService.JoinAsSenderAsync(
                result.Payload.ServerUrl,
                result.Payload.SessionId,
                result.Payload.SessionToken);

            _sessionService.JoinAsSender(
                result.Payload.SessionId,
                result.Payload.SessionToken);

            await Shell.Current.GoToAsync("..");
            return true;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            StatusMessage = "Scan failed. Try again.";
#if ANDROID || IOS
            IsMobileCameraActive = HasCameraPermission;
#elif WINDOWS
            IsWindowsCameraActive = HasCameraPermission;
#endif
            return false;
        }
    }
}
