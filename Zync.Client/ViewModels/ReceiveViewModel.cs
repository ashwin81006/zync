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
    private readonly ITransferService _transferService;
    private readonly IStorageService _storageService;

    private CancellationTokenSource? _receiveCts;
    private TransferApprovedDto? _activeApproval;
    private readonly List<TransferItemMetadataDto> _expectedItems = new();
    private readonly SemaphoreSlim _receiveGate = new(1, 1);

    private string _sessionStateLabel = "Ready to receive";
    private string _instructionLabel = "Start a session to generate a one-time QR code.";
    private string? _errorMessage;
    private ImageSource? _qrImageSource;
    private bool _hasActiveSession;
    private bool _isBusy;
    private bool _isReceiving;
    private bool _hasSavedReceivedItems;
    private double _receiveProgress;
    private string _receiveProgressText = string.Empty;
    private string _receiveSpeedText = string.Empty;
    private BatchMetadataDto? _pendingBatch;

    public ObservableCollection<TransferItemMetadataDto> IncomingItems { get; } = new();
    public ObservableCollection<ReceivedItemResult> ReceivedItems { get; } = new();

    public string SessionStateLabel
    {
        get => _sessionStateLabel;
        set => SetProperty(ref _sessionStateLabel, value);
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
            {
                OnPropertyChanged(nameof(CanStartSession));
                OnPropertyChanged(nameof(ShowStartButton));
                OnPropertyChanged(nameof(ShowReceiveMoreButton));
            }
        }
    }

    public bool CanStartSession => !HasActiveSession;
    public bool ShowStartButton => CanStartSession && !HasReceivedItems;
    public bool ShowReceiveMoreButton => CanStartSession && HasReceivedItems;

    public bool IsBusy
    {
        get => _isBusy;
        set => SetProperty(ref _isBusy, value);
    }

    public bool IsReceiving
    {
        get => _isReceiving;
        private set => SetProperty(ref _isReceiving, value);
    }

    public double ReceiveProgress
    {
        get => _receiveProgress;
        private set => SetProperty(ref _receiveProgress, value);
    }

    public string ReceiveProgressText
    {
        get => _receiveProgressText;
        private set => SetProperty(ref _receiveProgressText, value);
    }

    public string ReceiveSpeedText
    {
        get => _receiveSpeedText;
        private set => SetProperty(ref _receiveSpeedText, value);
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
    public bool HasReceivedItems => ReceivedItems.Count > 0;
    public bool HasSavedFiles => ReceivedItems.Any(i => !string.IsNullOrWhiteSpace(i.SavedFilePath));

    public string PendingBatchSummary => PendingBatch is null
        ? string.Empty
        : string.IsNullOrWhiteSpace(PendingBatch.SenderDeviceName)
            ? $"{PendingBatch.ItemCount} item(s) · {PendingBatch.FormattedTotalSize}"
            : $"{PendingBatch.SenderDeviceName} wants to send {PendingBatch.ItemCount} item(s) · {PendingBatch.FormattedTotalSize}";

    public ICommand StartSessionCommand { get; }
    public ICommand CancelSessionCommand { get; }
    public ICommand ApproveBatchCommand { get; }
    public ICommand RejectBatchCommand { get; }
    public ICommand CopyReceivedTextCommand { get; }
    public ICommand SaveAllToFolderCommand { get; }
    public ICommand ReceiveMoreCommand { get; }
    public ICommand GoBackCommand { get; }

    public ReceiveViewModel(
        ISessionService sessionService,
        IQrService qrService,
        IConnectionService connectionService,
        ITransferService transferService,
        IStorageService storageService)
    {
        _sessionService = sessionService;
        _qrService = qrService;
        _connectionService = connectionService;
        _transferService = transferService;
        _storageService = storageService;

        _sessionService.SessionChanged += OnSessionChanged;
        _connectionService.PeerPaired += OnPeerPaired;
        _connectionService.BatchApprovalRequested += OnBatchApprovalRequested;
        _connectionService.ItemAvailable += OnItemAvailable;
        _connectionService.ReceiveProgressChanged += OnReceiveProgressChanged;
        _connectionService.SessionCancelled += OnRemoteCancelled;
        _connectionService.PeerDisconnected += OnRemoteCancelled;

        StartSessionCommand = new Command(async () => await StartSessionAsync(), () => !IsBusy);
        CancelSessionCommand = new Command(async () => await CancelSessionAsync());
        ApproveBatchCommand = new Command(async () => await ApproveBatchAsync());
        RejectBatchCommand = new Command(async () => await RejectBatchAsync());
        CopyReceivedTextCommand = new Command<ReceivedItemResult>(async item => await CopyReceivedTextAsync(item));
        SaveAllToFolderCommand = new Command(async () => await SaveAllToFolderAsync());
        ReceiveMoreCommand = new Command(ResetForMoreFiles);
        GoBackCommand = new Command(async () => await Shell.Current.GoToAsync(".."));

        SyncFromSession(_sessionService.CurrentSession);
    }

    private async Task StartSessionAsync()
    {
        if (IsBusy)
            return;

        ErrorMessage = null;
        _hasSavedReceivedItems = false;
        PendingBatch = null;
        IncomingItems.Clear();
        ReceivedItems.Clear();
        NotifyReceivedItemsChanged();

        try
        {
            IsBusy = true;
            var remote = await _connectionService.CreateReceiverSessionAsync();
            var session = _sessionService.CreateReceiverSession(remote.ServerUrl, remote.SessionId, remote.SessionToken);
            SyncFromSession(session);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Could not start receiving session: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task CancelSessionAsync()
    {
        ErrorMessage = null;
        _receiveCts?.Cancel();

        try
        {
            await _connectionService.CancelSessionAsync("Cancelled by receiver.");
            _sessionService.CancelSession("Cancelled by receiver.");
            _sessionService.ResetToIdle();
            ResetTransferBuffers();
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
            _activeApproval = await _connectionService.ApproveBatchAsync();
            _sessionService.ApproveBatch();
            _sessionService.TransitionTo(SessionState.Transferring);

            _expectedItems.Clear();
            if (PendingBatch is not null)
                _expectedItems.AddRange(PendingBatch.Items);

            PendingBatch = null;
            IncomingItems.Clear();
            ReceivedItems.Clear();
            NotifyReceivedItemsChanged();

            _receiveCts = new CancellationTokenSource();
            IsReceiving = true;
            ReceiveProgress = 0;
            ReceiveProgressText = $"Receiving 0 of {_expectedItems.Count}...";
            ReceiveSpeedText = string.Empty;
            InstructionLabel = "Receiving and verifying incoming items...";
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
            ResetTransferBuffers();
            SyncFromSession(_sessionService.CurrentSession);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    public void CleanupOnExit()
    {
        var session = _sessionService.CurrentSession;
        if (session.Role == SessionRole.Receiver && session.State == SessionState.WaitingForScan)
        {
            _ = _connectionService.CancelSessionAsync("Left receive screen before pairing.");
            _sessionService.CancelSession("Left receive screen before pairing.");
            _sessionService.ResetToIdle();
        }

        // Only delete unsaved received files when no transfer is actively running
        if (!IsReceiving && !_sessionService.CurrentSession.IsActive)
        {
            DeleteUnsavedReceivedFiles();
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
            InstructionLabel = "Incoming transfer request. Review and approve or decline.";
        });
    }

    private void OnReceiveProgressChanged(object? sender, TransferProgressDto progress)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (!IsReceiving)
                return;

            ReceiveProgress = progress.ProgressFraction;
            ReceiveProgressText = $"Receiving {progress.CurrentItemIndex} of {progress.TotalItems}: {progress.CurrentItemName} ({progress.ProgressPercent}%)";
            ReceiveSpeedText = progress.FormattedSpeed;
        });
    }

    private void OnItemAvailable(object? sender, UploadedItemDto uploaded)
    {
        MainThread.BeginInvokeOnMainThread(async () =>
        {
            await _receiveGate.WaitAsync();
            try
            {
                if (_activeApproval is null || _receiveCts is null)
                    return;

                var metadata = _expectedItems.FirstOrDefault(i => i.Id == uploaded.ItemId);
                if (metadata is null)
                    return;

                long totalExpectedBytes = Math.Max(_expectedItems.Sum(i => i.SizeBytes), 1);
                long bytesBefore = ReceivedItems.Sum(r =>
                    _expectedItems.FirstOrDefault(e => e.Id == r.ItemId)?.SizeBytes ?? 0);

                var bytesProgress = new Progress<long>(bytesRead =>
                {
                    double fraction = Math.Clamp((double)(bytesBefore + bytesRead) / totalExpectedBytes, 0, 1);
                    ReceiveProgress = fraction;
                    ReceiveProgressText = $"Receiving {ReceivedItems.Count + 1} of {_expectedItems.Count}: {metadata.DisplayTitle}";
                });

                var result = await _transferService.ReceiveItemAsync(
                    _connectionService.ActiveServerUrl,
                    _activeApproval.SessionId,
                    _activeApproval.TransferSecret,
                    metadata,
                    uploaded,
                    bytesProgress,
                    _receiveCts.Token);

                ReceivedItems.Add(result);
                NotifyReceivedItemsChanged();

                ReceiveProgress = Math.Clamp((double)ReceivedItems.Count / Math.Max(_expectedItems.Count, 1), 0, 1);
                ReceiveProgressText = $"Verified {ReceivedItems.Count} of {_expectedItems.Count}";

                if (ReceivedItems.Count >= _expectedItems.Count)
                {
                    _sessionService.TransitionTo(SessionState.Verifying);
                    await _connectionService.ConfirmBatchCompletedAsync();
                    _sessionService.CompleteAndCloseSession();
                    _sessionService.ResetToIdle();
                    await _connectionService.DisconnectAsync();

                    IsReceiving = false;
                    ResetTransferBuffers();
                    SessionStateLabel = "Transfer complete";
                    InstructionLabel = "All items verified and saved. Session closed.";
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled by user
            }
            catch (Exception ex)
            {
                IsReceiving = false;
                ErrorMessage = $"Verification failed: {ex.Message}";
                await _connectionService.CancelSessionAsync(ex.Message);
                _sessionService.CancelSession(ex.Message);
                _sessionService.ResetToIdle();
                ResetTransferBuffers();
            }
            finally
            {
                _receiveGate.Release();
            }
        });
    }

    private void OnRemoteCancelled(object? sender, string reason)
    {
        MainThread.BeginInvokeOnMainThread(async () =>
        {
            if (!_sessionService.CurrentSession.IsActive)
            {
                IsReceiving = false;
                ResetTransferBuffers();
                return;
            }

            _receiveCts?.Cancel();
            await _connectionService.DisconnectAsync();

            _sessionService.CancelSession(reason);
            _sessionService.ResetToIdle();
            ErrorMessage = reason;

            IsReceiving = false;
            ResetTransferBuffers();
        });
    }

    private async Task CopyReceivedTextAsync(ReceivedItemResult? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.TextContent))
            return;

        await Clipboard.Default.SetTextAsync(item.TextContent);
        InstructionLabel = "Copied to clipboard.";
    }

    private async Task SaveAllToFolderAsync()
    {
        ErrorMessage = null;

        try
        {
            var chosenFolder = await _storageService.SaveItemsToChosenFolderAsync(ReceivedItems);
            if (!string.IsNullOrWhiteSpace(chosenFolder))
            {
                _hasSavedReceivedItems = true;
                InstructionLabel = $"Saved all files to: {chosenFolder}";
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Could not save files: {ex.Message}";
        }
    }

    private void ResetForMoreFiles()
    {
        ErrorMessage = null;
        DeleteUnsavedReceivedFiles();
        ReceivedItems.Clear();
        _hasSavedReceivedItems = false;
        NotifyReceivedItemsChanged();
        SyncFromSession(_sessionService.CurrentSession);
    }

    private void DeleteUnsavedReceivedFiles()
    {
        if (_hasSavedReceivedItems || ReceivedItems.Count == 0)
            return;

        foreach (var item in ReceivedItems)
            _storageService.DeleteIfExists(item.SavedFilePath);

        ReceivedItems.Clear();
        NotifyReceivedItemsChanged();
    }

    private void NotifyReceivedItemsChanged()
    {
        OnPropertyChanged(nameof(HasReceivedItems));
        OnPropertyChanged(nameof(HasSavedFiles));
        OnPropertyChanged(nameof(ShowStartButton));
        OnPropertyChanged(nameof(ShowReceiveMoreButton));
    }

    private void ResetTransferBuffers()
    {
        _activeApproval = null;
        _expectedItems.Clear();
        PendingBatch = null;
        IncomingItems.Clear();
        IsReceiving = false;
        ReceiveProgress = 0;
        ReceiveProgressText = string.Empty;
        ReceiveSpeedText = string.Empty;
    }

    private void OnSessionChanged(object? sender, TransferSession session)
    {
        MainThread.BeginInvokeOnMainThread(() => SyncFromSession(session));
    }

    private void SyncFromSession(TransferSession session)
    {
        HasActiveSession = session.IsActive;
        if (!session.IsActive)
        {
            IsReceiving = false;
            ReceiveProgress = 0;
            ReceiveProgressText = string.Empty;
            ReceiveSpeedText = string.Empty;
        }
        SessionStateLabel = session.State switch
        {
            SessionState.Idle => HasReceivedItems ? "Transfer complete" : "Ready to receive",
            SessionState.WaitingForScan => "Waiting for scan",
            SessionState.Paired => "Device connected",
            SessionState.AwaitingApproval => "Incoming request",
            SessionState.Transferring => "Receiving items",
            SessionState.Verifying => "Verifying batch",
            _ => session.State.ToString()
        };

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
            if (!HasPendingBatch && !IsReceiving && session.State == SessionState.Paired)
                InstructionLabel = "Connected — waiting for sender to submit items...";
        }
        else
        {
            QrImageSource = null;
            if (!HasReceivedItems)
                InstructionLabel = "Start a session to generate a one-time QR code.";
        }
    }
}
