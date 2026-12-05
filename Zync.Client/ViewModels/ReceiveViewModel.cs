using System.Collections.ObjectModel;
using System.Windows.Input;
using Zync.Client.Services;
using Zync.Contracts.Enums;
using Zync.Contracts.Models;

namespace Zync.Client.ViewModels;

public class ReceiveViewModel : BaseViewModel
{
    private readonly ISessionService _sessionService;
    private readonly IQrService _qrService;
    private readonly IConnectionService _connectionService;

    private string _serverUrlInput;
    private string _sessionStateLabel = "Idle";
    private string _sessionIdLabel = "No active session";
    private string _instructionLabel = "Start a session to generate a one-time QR code.";
    private string? _errorMessage;
    private ImageSource? _qrImageSource;
    private bool _hasActiveSession;
    private bool _isBusy;
    private BatchMetadataDto? _pendingBatch;

    public ObservableCollection<TransferItemMetadataDto> IncomingItems { get; } = new();

    public string ServerUrlInput
    {
        get => _serverUrlInput;
        set
        {
            if (SetProperty(ref _serverUrlInput, value))
                _connectionService.DefaultServerUrl = value;
        }
    }

    public string SessionStateLabel
    {
        get => _sessionStateLabel;
        set => SetProperty(ref _sessionStateLabel, value);
    }

    public string SessionIdLabel
    {
        get => _sessionIdLabel;
        set => SetProperty(ref _sessionIdLabel, value);
    }

    public string InstructionLabel
    {
        get => _instructionLabel;
        set => SetProperty(ref _instructionLabel, value);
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

    public ImageSource? QrImageSource
    {
        get => _qrImageSource;
        private set
        {
            if (SetProperty(ref _qrImageSource, value))
                OnPropertyChanged(nameof(HasQrImage));
        }
    }

    public bool HasQrImage => QrImageSource is not null;

    public bool HasActiveSession
    {
        get => _hasActiveSession;
        set
        {
            if (SetProperty(ref _hasActiveSession, value))
                OnPropertyChanged(nameof(CanStartSession));
        }
    }

    public bool CanStartSession => !HasActiveSession;

    public bool IsBusy
    {
        get => _isBusy;
        set => SetProperty(ref _isBusy, value);
    }

    public BatchMetadataDto? PendingBatch
    {
        get => _pendingBatch;
        private set
        {
            if (SetProperty(ref _pendingBatch, value))
            {
                OnPropertyChanged(nameof(HasPendingBatch));
                OnPropertyChanged(nameof(PendingBatchSummary));
            }
        }
    }

    public bool HasPendingBatch => PendingBatch is not null;

    public string PendingBatchSummary => PendingBatch is null
        ? string.Empty
        : $"{PendingBatch.BatchType} batch · {PendingBatch.ItemCount} item(s) · {PendingBatch.FormattedTotalSize}";

    public ICommand StartSessionCommand { get; }
    public ICommand CancelSessionCommand { get; }
    public ICommand ApproveBatchCommand { get; }
    public ICommand RejectBatchCommand { get; }

    public ReceiveViewModel(
        ISessionService sessionService,
        IQrService qrService,
        IConnectionService connectionService)
    {
        _sessionService = sessionService;
        _qrService = qrService;
        _connectionService = connectionService;
        _serverUrlInput = _connectionService.DefaultServerUrl;

        _sessionService.SessionChanged += OnSessionChanged;
        _connectionService.PeerPaired += OnPeerPaired;
        _connectionService.BatchApprovalRequested += OnBatchApprovalRequested;
        _connectionService.SessionCancelled += OnRemoteCancelled;
        _connectionService.PeerDisconnected += OnRemoteCancelled;

        StartSessionCommand = new Command(async () => await StartSessionAsync(), () => !IsBusy);
        CancelSessionCommand = new Command(async () => await CancelSessionAsync());
        ApproveBatchCommand = new Command(async () => await ApproveBatchAsync());
        RejectBatchCommand = new Command(async () => await RejectBatchAsync());

        SyncFromSession(_sessionService.CurrentSession);
    }

    private async Task StartSessionAsync()
    {
        if (IsBusy)
            return;

        ErrorMessage = null;
        PendingBatch = null;
        IncomingItems.Clear();

        try
        {
            IsBusy = true;
            _connectionService.DefaultServerUrl = ServerUrlInput;
            var remote = await _connectionService.CreateReceiverSessionAsync();
            var session = _sessionService.CreateReceiverSession(remote.ServerUrl, remote.SessionId, remote.SessionToken);
            SyncFromSession(session);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Could not connect to server ({ServerUrlInput}): {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task CancelSessionAsync()
    {
        ErrorMessage = null;

        try
        {
            await _connectionService.CancelSessionAsync("Cancelled by receiver.");
            _sessionService.CancelSession("Cancelled by receiver.");
            _sessionService.ResetToIdle();
            PendingBatch = null;
            IncomingItems.Clear();
            SyncFromSession(_sessionService.CurrentSession);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    private async Task ApproveBatchAsync()
    {
        ErrorMessage = null;

        try
        {
            await _connectionService.ApproveBatchAsync();
            _sessionService.ApproveBatch();
            PendingBatch = null;
            IncomingItems.Clear();
            InstructionLabel = "Batch approved — ready for Phase 6 transfer.";
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    private async Task RejectBatchAsync()
    {
        ErrorMessage = null;

        try
        {
            await _connectionService.RejectBatchAsync("Batch rejected by receiver.");
            _sessionService.CancelSession("Batch rejected by receiver.");
            _sessionService.ResetToIdle();
            PendingBatch = null;
            IncomingItems.Clear();
            SyncFromSession(_sessionService.CurrentSession);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    public void CleanupIfWaiting()
    {
        var session = _sessionService.CurrentSession;
        if (session.Role == SessionRole.Receiver && session.State == SessionState.WaitingForScan)
        {
            _ = _connectionService.CancelSessionAsync("Left receive screen before pairing.");
            _sessionService.CancelSession("Left receive screen before pairing.");
            _sessionService.ResetToIdle();
        }
    }

    private void OnPeerPaired(object? sender, string sessionId)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (_sessionService.CurrentSession.Role == SessionRole.Receiver &&
                _sessionService.CurrentSession.State == SessionState.WaitingForScan)
            {
                _sessionService.MarkConnectionEstablished();
            }
        });
    }

    private void OnBatchApprovalRequested(object? sender, BatchMetadataDto batch)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (_sessionService.CurrentSession.Role != SessionRole.Receiver)
                return;

            if (_sessionService.CurrentSession.State == SessionState.Paired)
                _sessionService.TransitionTo(SessionState.AwaitingApproval);

            IncomingItems.Clear();
            foreach (var item in batch.Items)
                IncomingItems.Add(item);

            PendingBatch = batch;
            InstructionLabel = "Incoming transfer request. Review and approve or reject.";
        });
    }

    private void OnRemoteCancelled(object? sender, string reason)
    {
        MainThread.BeginInvokeOnMainThread(async () =>
        {
            await _connectionService.DisconnectAsync();
            if (_sessionService.CurrentSession.IsActive)
            {
                _sessionService.CancelSession(reason);
                _sessionService.ResetToIdle();
            }

            PendingBatch = null;
            IncomingItems.Clear();
            ErrorMessage = reason;
        });
    }

    private void OnSessionChanged(object? sender, TransferSession session)
    {
        MainThread.BeginInvokeOnMainThread(() => SyncFromSession(session));
    }

    private void SyncFromSession(TransferSession session)
    {
        HasActiveSession = session.IsActive;
        SessionStateLabel = session.State == SessionState.Idle
            ? "Idle"
            : $"{session.State} ({session.Role})";

        SessionIdLabel = string.IsNullOrWhiteSpace(session.SessionId)
            ? "No active session"
            : $"Session: {session.SessionId}";

        if (session.IsQrValid)
        {
            InstructionLabel = "Scan this QR code with the sending device. Valid until scanned.";
            var payloadText = _qrService.SerializePayload(session);
            var pngBytes = _qrService.GenerateQrPng(payloadText, pixelsPerModule: 12);
            QrImageSource = ImageSource.FromStream(() => new MemoryStream(pngBytes));
        }
        else if (session.IsActive && session.IsQrConsumed)
        {
            QrImageSource = null;
            if (!HasPendingBatch && session.State == SessionState.Paired)
                InstructionLabel = "Connection established — QR code invalidated. Waiting for sender batch...";
        }
        else
        {
            QrImageSource = null;
            InstructionLabel = "Start a session to generate a one-time QR code.";
        }
    }
}
