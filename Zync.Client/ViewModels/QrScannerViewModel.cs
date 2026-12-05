using System.Windows.Input;
using Zync.Client.Services;
using Zync.Contracts.Enums;

namespace Zync.Client.ViewModels;

public class QrScannerViewModel : BaseViewModel
{
    private readonly IQrService _qrService;
    private readonly ISessionService _sessionService;
    private readonly IConnectionService _connectionService;

    private bool _isCameraActive;
    private bool _hasCameraPermission;
    private string? _errorMessage;
    private string _statusMessage = "Point your camera at the receiver's Zync QR code.";

    public bool IsCameraActive
    {
        get => _isCameraActive;
        set
        {
            if (SetProperty(ref _isCameraActive, value))
                OnPropertyChanged(nameof(ShowCameraUnavailableCard));
        }
    }

    public bool ShowCameraUnavailableCard => !IsCameraActive;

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
        IsCameraActive = HasCameraPermission;

        StatusMessage = HasCameraPermission
            ? "Point your camera at the receiver's Zync QR code."
            : "Camera permission was denied. Enable camera access in settings to scan QR codes.";
#else
        HasCameraPermission = false;
        IsCameraActive = false;
        StatusMessage = "Camera scanning is available on mobile devices. Please use your phone to scan a QR code.";
#endif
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
            IsCameraActive = false;
            StatusMessage = $"QR detected — connecting to {result.Payload.ServerUrl}...";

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
            IsCameraActive = HasCameraPermission;
            return false;
        }
    }
}
