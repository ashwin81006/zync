using System.Collections.ObjectModel;
using System.Windows.Input;
using Zync.Client.Services;
using Zync.Client.Views;
using Zync.Contracts.Enums;
using Zync.Contracts.Models;

namespace Zync.Client.ViewModels;

public class SendViewModel : BaseViewModel, IQueryAttributable
{
    private readonly IFileSelectionService _fileSelectionService;
    private readonly ISessionService _sessionService;
    private readonly IConnectionService _connectionService;

    private TransferBatchType _batchType = TransferBatchType.File;
    private bool _isBusy;
    private string _textOrLinkInput = string.Empty;
    private string? _validationMessage;
    private string? _statusMessage;
    private TransferBatch? _preparedBatch;
    private bool _hasActiveSenderSession;

    public ObservableCollection<TransferItem> SelectedItems { get; } = new();

    public TransferBatchType BatchType
    {
        get => _batchType;
        private set
        {
            if (SetProperty(ref _batchType, value))
            {
                OnPropertyChanged(nameof(IsFileMode));
                OnPropertyChanged(nameof(IsImageMode));
                OnPropertyChanged(nameof(IsLinkOrTextMode));
                OnPropertyChanged(nameof(IsBinaryMode));
                OnPropertyChanged(nameof(CanEditBatch));
                OnPropertyChanged(nameof(PageTitle));
                OnPropertyChanged(nameof(ModeSubtitle));
                OnPropertyChanged(nameof(PickerButtonText));
                OnPropertyChanged(nameof(EmptyTitle));
                OnPropertyChanged(nameof(EmptyDescription));
            }
        }
    }

    public bool IsFileMode => BatchType == TransferBatchType.File;
    public bool IsImageMode => BatchType == TransferBatchType.Image;
    public bool IsLinkOrTextMode => BatchType == TransferBatchType.LinkOrText;
    public bool IsBinaryMode => (IsFileMode || IsImageMode) && !HasActiveSenderSession;
    public bool CanEditBatch => !HasActiveSenderSession;

    public bool HasActiveSenderSession
    {
        get => _hasActiveSenderSession;
        private set
        {
            if (SetProperty(ref _hasActiveSenderSession, value))
            {
                OnPropertyChanged(nameof(IsBinaryMode));
                OnPropertyChanged(nameof(CanEditBatch));
            }
        }
    }

    public string PageTitle => BatchType switch
    {
        TransferBatchType.Image => "Send images",
        TransferBatchType.LinkOrText => "Send link or text",
        _ => "Send files"
    };

    public string ModeSubtitle => BatchType switch
    {
        TransferBatchType.Image => "Image batch · Lossless transfer",
        TransferBatchType.LinkOrText => "Link / Text batch · Instant structured payload",
        _ => "File batch · Chunked binary stream"
    };

    public string PickerButtonText => BatchType switch
    {
        TransferBatchType.Image => "+ Select images",
        _ => "+ Select files"
    };

    public string EmptyTitle => BatchType switch
    {
        TransferBatchType.Image => "No images selected",
        TransferBatchType.LinkOrText => "Nothing added yet",
        _ => "No files selected"
    };

    public string EmptyDescription => BatchType switch
    {
        TransferBatchType.Image => "Choose photos or screenshots to send in this batch.",
        TransferBatchType.LinkOrText => "Paste a URL (https://...) or text snippet above to add it.",
        _ => "Choose PDFs, documents, videos, or other files to send."
    };

    public int ItemCount => SelectedItems.Count;
    public long TotalSizeBytes => SelectedItems.Sum(i => i.SizeBytes);
    public string FormattedTotalSize => TransferItem.FormatBytes(TotalSizeBytes);
    public bool HasItems => SelectedItems.Count > 0;
    public bool IsEmpty => SelectedItems.Count == 0;
    public string ItemCountLabel => ItemCount == 1 ? "1 item in batch" : $"{ItemCount} items in batch";

    public bool IsBusy
    {
        get => _isBusy;
        set => SetProperty(ref _isBusy, value);
    }

    public string TextOrLinkInput
    {
        get => _textOrLinkInput;
        set => SetProperty(ref _textOrLinkInput, value);
    }

    public string? ValidationMessage
    {
        get => _validationMessage;
        set
        {
            if (SetProperty(ref _validationMessage, value))
                OnPropertyChanged(nameof(HasValidationMessage));
        }
    }

    public bool HasValidationMessage => !string.IsNullOrWhiteSpace(ValidationMessage);

    public string? StatusMessage
    {
        get => _statusMessage;
        set
        {
            if (SetProperty(ref _statusMessage, value))
                OnPropertyChanged(nameof(HasStatusMessage));
        }
    }

    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);

    public TransferBatch? PreparedBatch
    {
        get => _preparedBatch;
        private set => SetProperty(ref _preparedBatch, value);
    }

    public ICommand PickBinaryItemsCommand { get; }
    public ICommand AddTextOrLinkCommand { get; }
    public ICommand RemoveItemCommand { get; }
    public ICommand ClearBatchCommand { get; }
    public ICommand PrepareAndScanCommand { get; }
    public ICommand CancelSessionCommand { get; }

    public SendViewModel(
        IFileSelectionService fileSelectionService,
        ISessionService sessionService,
        IConnectionService connectionService)
    {
        _fileSelectionService = fileSelectionService;
        _sessionService = sessionService;
        _connectionService = connectionService;

        _connectionService.BatchApproved += OnBatchApproved;
        _connectionService.SessionCancelled += OnRemoteCancelled;
        _connectionService.PeerDisconnected += OnRemoteCancelled;

        PickBinaryItemsCommand = new Command(async () => await PickBinaryItemsAsync(), () => !IsBusy);
        AddTextOrLinkCommand = new Command(AddTextOrLink);
        RemoveItemCommand = new Command<TransferItem>(RemoveItem);
        ClearBatchCommand = new Command(ClearBatch);
        PrepareAndScanCommand = new Command(async () => await PrepareAndScanAsync());
        CancelSessionCommand = new Command(async () => await CancelSessionAsync());
    }

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        if (!query.TryGetValue("mode", out var rawMode) || rawMode is null)
            return;

        var mode = rawMode.ToString()?.ToLowerInvariant();
        var nextType = mode switch
        {
            "image" => TransferBatchType.Image,
            "text" => TransferBatchType.LinkOrText,
            _ => TransferBatchType.File
        };

        if (nextType != BatchType && !HasActiveSenderSession)
        {
            BatchType = nextType;
            ClearBatch();
        }
    }

    public async void TrySubmitPreparedBatch()
    {
        var session = _sessionService.CurrentSession;

        if (session.State == SessionState.Paired &&
            session.Role == SessionRole.Sender &&
            PreparedBatch is not null &&
            session.ActiveBatch is null)
        {
            try
            {
                _sessionService.SubmitBatch(PreparedBatch);
                await _connectionService.SubmitBatchAsync(BatchMetadataDto.FromBatch(PreparedBatch));
                HasActiveSenderSession = true;
                StatusMessage = $"Paired with session {session.SessionId}. Batch submitted — waiting for receiver approval.";
            }
            catch (Exception ex)
            {
                ValidationMessage = ex.Message;
            }
        }
        else
        {
            HasActiveSenderSession = session.IsActive && session.Role == SessionRole.Sender;
        }
    }

    private void OnBatchApproved(object? sender, string sessionId)
    {
        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (_sessionService.CurrentSession.Role == SessionRole.Sender &&
                _sessionService.CurrentSession.State == SessionState.AwaitingApproval)
            {
                _sessionService.TransitionTo(SessionState.Approved);
                StatusMessage = "Receiver approved the batch! Ready for Phase 6 transfer.";
            }
        });
    }

    private void OnRemoteCancelled(object? sender, string reason)
    {
        MainThread.BeginInvokeOnMainThread(async () =>
        {
            await _connectionService.DisconnectAsync();
            if (_sessionService.CurrentSession.IsActive && _sessionService.CurrentSession.Role == SessionRole.Sender)
            {
                _sessionService.CancelSession(reason);
                _sessionService.ResetToIdle();
            }

            HasActiveSenderSession = false;
            PreparedBatch = null;
            ValidationMessage = reason;
            StatusMessage = null;
        });
    }

    private async Task PickBinaryItemsAsync()
    {
        if (IsBusy || IsLinkOrTextMode || HasActiveSenderSession)
            return;

        try
        {
            IsBusy = true;
            ValidationMessage = null;
            StatusMessage = null;

            var picked = IsImageMode
                ? await _fileSelectionService.PickImagesAsync()
                : await _fileSelectionService.PickFilesAsync();

            foreach (var item in picked)
            {
                bool alreadyAdded = !string.IsNullOrWhiteSpace(item.FullPath) &&
                    SelectedItems.Any(i => string.Equals(i.FullPath, item.FullPath, StringComparison.OrdinalIgnoreCase));

                if (!alreadyAdded)
                    SelectedItems.Add(item);
            }

            PreparedBatch = null;
            NotifyBatchChanged();
        }
        catch (Exception ex)
        {
            ValidationMessage = $"Could not select {(IsImageMode ? "images" : "files")}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void AddTextOrLink()
    {
        if (HasActiveSenderSession)
            return;

        ValidationMessage = null;
        StatusMessage = null;

        var candidate = TextOrLinkInput?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            ValidationMessage = "Please enter a URL or text snippet to add.";
            return;
        }

        var item = TransferItem.FromLinkOrText(candidate);
        if (SelectedItems.Any(i => i.Type == item.Type &&
            string.Equals(i.TextContent, item.TextContent, StringComparison.Ordinal)))
        {
            ValidationMessage = "This item is already in the batch.";
            return;
        }

        SelectedItems.Add(item);
        TextOrLinkInput = string.Empty;
        PreparedBatch = null;
        NotifyBatchChanged();
    }

    private void RemoveItem(TransferItem? item)
    {
        if (item is null || HasActiveSenderSession)
            return;

        if (SelectedItems.Remove(item))
        {
            ValidationMessage = null;
            StatusMessage = null;
            PreparedBatch = null;
            NotifyBatchChanged();
        }
    }

    private void ClearBatch()
    {
        if (HasActiveSenderSession)
            return;

        SelectedItems.Clear();
        TextOrLinkInput = string.Empty;
        ValidationMessage = null;
        StatusMessage = null;
        PreparedBatch = null;
        NotifyBatchChanged();
    }

    private async Task PrepareAndScanAsync()
    {
        ValidationMessage = null;
        StatusMessage = null;

        if (_sessionService.CurrentSession.State != SessionState.Idle)
        {
            ValidationMessage = $"A session is already active ({_sessionService.CurrentSession.State}). Cancel it before starting a new scan.";
            return;
        }

        if (IsEmpty)
        {
            PreparedBatch = null;
            ValidationMessage = $"Please add at least one item to prepare a {BatchType} batch.";
            return;
        }

        try
        {
            PreparedBatch = TransferBatch.Create(BatchType, SelectedItems);
            await Shell.Current.GoToAsync(nameof(QrScannerPage));
        }
        catch (Exception ex)
        {
            ValidationMessage = ex.Message;
        }
    }

    private async Task CancelSessionAsync()
    {
        await _connectionService.CancelSessionAsync("Cancelled by sender.");
        _sessionService.CancelSession("Cancelled by sender.");
        _sessionService.ResetToIdle();
        HasActiveSenderSession = false;
        PreparedBatch = null;
        StatusMessage = "Session cancelled and returned to Idle.";
    }

    private void NotifyBatchChanged()
    {
        OnPropertyChanged(nameof(ItemCount));
        OnPropertyChanged(nameof(TotalSizeBytes));
        OnPropertyChanged(nameof(FormattedTotalSize));
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ItemCountLabel));
    }
}
