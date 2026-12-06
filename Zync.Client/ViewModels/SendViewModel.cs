using System.Collections.ObjectModel;
using System.Windows.Input;
using Zync.Client.Services;
using Zync.Client.Views;
using Zync.Contracts.Enums;
using Zync.Contracts.Models;

namespace Zync.Client.ViewModels;

public class SendViewModel : BaseViewModel, IQueryAttributable
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".heic", ".heif"
    };

    private readonly IFileSelectionService _fileSelectionService;
    private readonly ISessionService _sessionService;
    private readonly IConnectionService _connectionService;
    private readonly ITransferService _transferService;
    private readonly ISharedContentService _sharedContentService;

    private CancellationTokenSource? _transferCts;
    private TransferBatchType _batchType = TransferBatchType.File;
    private bool _isBusy;
    private string _textOrLinkInput = string.Empty;
    private string? _validationMessage;
    private string? _statusMessage;
    private TransferBatch? _preparedBatch;
    private bool _hasActiveSenderSession;
    private bool _isTransferring;
    private bool _batchCompletedByReceiver;
    private double _transferProgress;
    private string _transferProgressText = string.Empty;
    private string _transferSpeedText = string.Empty;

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
                OnPropertyChanged(nameof(ShowClearButton));
                OnPropertyChanged(nameof(ShowAddMoreButton));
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
    public bool ShowAddMoreButton => HasItems && IsBinaryMode;

    public bool HasActiveSenderSession
    {
        get => _hasActiveSenderSession;
        private set
        {
            if (SetProperty(ref _hasActiveSenderSession, value))
            {
                OnPropertyChanged(nameof(IsBinaryMode));
                OnPropertyChanged(nameof(CanEditBatch));
                OnPropertyChanged(nameof(ShowClearButton));
                OnPropertyChanged(nameof(ShowAddMoreButton));
            }
        }
    }

    public bool IsTransferring
    {
        get => _isTransferring;
        private set => SetProperty(ref _isTransferring, value);
    }

    public double TransferProgress
    {
        get => _transferProgress;
        private set => SetProperty(ref _transferProgress, value);
    }

    public string TransferProgressText
    {
        get => _transferProgressText;
        private set => SetProperty(ref _transferProgressText, value);
    }

    public string TransferSpeedText
    {
        get => _transferSpeedText;
        private set => SetProperty(ref _transferSpeedText, value);
    }

    public string PageTitle => BatchType switch
    {
        TransferBatchType.Image => "Send images",
        TransferBatchType.LinkOrText => "Send link or text",
        _ => "Send files"
    };

    public string ModeSubtitle => BatchType switch
    {
        TransferBatchType.Image => "Photos, screenshots & pasted images",
        TransferBatchType.LinkOrText => "URLs, notes & snippets",
        _ => "Documents, videos & files"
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
        TransferBatchType.Image => OperatingSystem.IsWindows()
            ? "Select images, drag & drop them here, or press Ctrl+V to paste."
            : "Choose photos or screenshots to send in this batch.",
        TransferBatchType.LinkOrText => "Paste a URL (https://...) or text snippet above to add it.",
        _ => OperatingSystem.IsWindows()
            ? "Choose files or drag & drop them here to send."
            : "Choose PDFs, documents, videos, or other files to send."
    };

    public int ItemCount => SelectedItems.Count;
    public long TotalSizeBytes => SelectedItems.Sum(i => i.SizeBytes);
    public string FormattedTotalSize => TransferItem.FormatBytes(TotalSizeBytes);
    public bool HasItems => SelectedItems.Count > 0;
    public bool IsEmpty => SelectedItems.Count == 0;
    public bool ShowClearButton => HasItems && CanEditBatch;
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
    public ICommand PasteFromClipboardCommand { get; }
    public ICommand AddTextOrLinkCommand { get; }
    public ICommand RemoveItemCommand { get; }
    public ICommand ClearBatchCommand { get; }
    public ICommand PrepareAndScanCommand { get; }
    public ICommand CancelSessionCommand { get; }
    public ICommand GoBackCommand { get; }

    public SendViewModel(
        IFileSelectionService fileSelectionService,
        ISessionService sessionService,
        IConnectionService connectionService,
        ITransferService transferService,
        ISharedContentService sharedContentService)
    {
        _fileSelectionService = fileSelectionService;
        _sessionService = sessionService;
        _connectionService = connectionService;
        _transferService = transferService;
        _sharedContentService = sharedContentService;

        _connectionService.BatchApproved += OnBatchApproved;
        _connectionService.BatchCompleted += OnBatchCompleted;
        _connectionService.SessionCancelled += OnRemoteCancelled;
        _connectionService.PeerDisconnected += OnRemoteCancelled;

        PickBinaryItemsCommand = new Command(async () => await PickBinaryItemsAsync(), () => !IsBusy);
        PasteFromClipboardCommand = new Command(async () => await PasteFromClipboardAsync());
        AddTextOrLinkCommand = new Command(AddTextOrLink);
        RemoveItemCommand = new Command<TransferItem>(RemoveItem);
        ClearBatchCommand = new Command(ClearBatch);
        PrepareAndScanCommand = new Command(async () => await PrepareAndScanAsync());
        CancelSessionCommand = new Command(async () => await CancelSessionAsync());
        GoBackCommand = new Command(async () => await Shell.Current.GoToAsync(".."));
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

    public void ConsumePendingSharedContent()
    {
        if (HasActiveSenderSession)
            return;

        var pending = _sharedContentService.ConsumePending();
        if (pending is null || pending.Items.Count == 0)
            return;

        if (pending.BatchType != BatchType)
        {
            BatchType = pending.BatchType;
            SelectedItems.Clear();
        }

        AddItemsWithoutDuplicates(pending.Items);
    }

    public void AddDroppedPaths(IEnumerable<string> paths)
    {
        if (HasActiveSenderSession || IsLinkOrTextMode)
            return;

        ValidationMessage = null;
        StatusMessage = null;

        var added = new List<TransferItem>();
        int skippedNonImages = 0;

        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                continue;

            var ext = Path.GetExtension(path);
            if (IsImageMode && !ImageExtensions.Contains(ext))
            {
                skippedNonImages++;
                continue;
            }

            var info = new FileInfo(path);
            added.Add(TransferItem.FromFile(info.Name, ext, path, info.Length, IsImageMode));
        }

        if (added.Count > 0)
            AddItemsWithoutDuplicates(added);

        if (skippedNonImages > 0)
            ValidationMessage = $"Skipped {skippedNonImages} non-image file(s) in Send images mode.";
    }

    public async Task PasteFromClipboardAsync()
    {
        if (HasActiveSenderSession)
            return;

        ValidationMessage = null;
        StatusMessage = null;

#if WINDOWS
        try
        {
            var dataPackage = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();

            if (IsLinkOrTextMode && dataPackage.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text))
            {
                var text = await dataPackage.GetTextAsync();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    TextOrLinkInput = text;
                    AddTextOrLink();
                    return;
                }
            }

            if (IsImageMode && dataPackage.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Bitmap))
            {
                var streamRef = await dataPackage.GetBitmapAsync();
                using var ras = await streamRef.OpenReadAsync();
                var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(ras);

                var cacheDir = Path.Combine(FileSystem.CacheDirectory, "zync-pasted");
                Directory.CreateDirectory(cacheDir);
                var fileName = $"pasted_{DateTime.Now:yyyyMMdd_HHmmssfff}.png";
                var destPath = Path.Combine(cacheDir, fileName);

                using (var destStream = File.Create(destPath))
                using (var winStream = destStream.AsRandomAccessStream())
                {
                    var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, winStream);
                    var pixels = await decoder.GetPixelDataAsync();
                    encoder.SetPixelData(
                        decoder.BitmapPixelFormat,
                        decoder.BitmapAlphaMode,
                        decoder.PixelWidth,
                        decoder.PixelHeight,
                        decoder.DpiX,
                        decoder.DpiY,
                        pixels.DetachPixelData());
                    await encoder.FlushAsync();
                }

                long size = new FileInfo(destPath).Length;
                AddItemsWithoutDuplicates([TransferItem.FromFile(fileName, ".png", destPath, size, isImage: true)]);
                return;
            }

            if (IsBinaryMode && dataPackage.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems))
            {
                var storageItems = await dataPackage.GetStorageItemsAsync();
                var paths = storageItems
                    .OfType<Windows.Storage.StorageFile>()
                    .Select(f => f.Path);
                AddDroppedPaths(paths);
                return;
            }

            ValidationMessage = IsImageMode
                ? "No image found in clipboard. Copy an image or screenshot first."
                : "No matching content found in clipboard.";
        }
        catch (Exception ex)
        {
            ValidationMessage = $"Could not paste from clipboard: {ex.Message}";
        }
#else
        if (IsLinkOrTextMode)
        {
            var text = await Clipboard.Default.GetTextAsync();
            if (!string.IsNullOrWhiteSpace(text))
            {
                TextOrLinkInput = text;
                AddTextOrLink();
                return;
            }
        }

        ValidationMessage = IsImageMode
            ? "Use + Select images or your gallery's Share → Zync option on mobile."
            : "Clipboard is empty.";
#endif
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
                var dto = BatchMetadataDto.FromBatch(PreparedBatch, DeviceInfo.Current.Name);
                await _connectionService.SubmitBatchAsync(dto);
                HasActiveSenderSession = true;
                StatusMessage = "Paired — waiting for receiver approval.";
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

    private void OnBatchApproved(object? sender, TransferApprovedDto approved)
    {
        MainThread.BeginInvokeOnMainThread(async () =>
        {
            if (_sessionService.CurrentSession.Role != SessionRole.Sender ||
                _sessionService.CurrentSession.State != SessionState.AwaitingApproval ||
                PreparedBatch is null)
                return;

            _batchCompletedByReceiver = false;
            _sessionService.TransitionTo(SessionState.Approved);
            _sessionService.TransitionTo(SessionState.Transferring);

            IsTransferring = true;
            TransferProgress = 0;
            TransferProgressText = "Starting transfer...";
            TransferSpeedText = string.Empty;
            StatusMessage = "Receiver approved — sending items...";

            _transferCts = new CancellationTokenSource();

            var progress = new Progress<TransferProgressDto>(p =>
            {
                TransferProgress = p.ProgressFraction;
                TransferProgressText = $"Sending {p.CurrentItemIndex} of {p.TotalItems}: {p.CurrentItemName} ({p.ProgressPercent}%)";
                TransferSpeedText = p.FormattedSpeed;
            });

            try
            {
                await Task.Run(() => _transferService.SendBatchAsync(
                    _connectionService.ActiveServerUrl,
                    approved.SessionId,
                    approved.TransferSecret,
                    PreparedBatch,
                    progress,
                    _transferCts.Token), _transferCts.Token);

                if (!_batchCompletedByReceiver && _sessionService.CurrentSession.State == SessionState.Transferring)
                {
                    if (!_connectionService.IsConnected)
                    {
                        _batchCompletedByReceiver = true;
                        _sessionService.CompleteAndCloseSession();
                        _sessionService.ResetToIdle();
                        IsTransferring = false;
                        HasActiveSenderSession = false;
                        PreparedBatch = null;
                        SelectedItems.Clear();
                        NotifyBatchChanged();
                        StatusMessage = "Transfer complete! Verified by receiver and session closed.";
                    }
                    else
                    {
                        _sessionService.TransitionTo(SessionState.Verifying);
                        TransferProgress = 1;
                        TransferProgressText = "Waiting for receiver verification...";
                        StatusMessage = "All items sent — waiting for receiver to verify...";
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Handled by CancelSessionAsync
            }
            catch (Exception ex)
            {
                IsTransferring = false;
                ValidationMessage = $"Transfer failed: {ex.Message}";
                await _connectionService.CancelSessionAsync(ex.Message);
                _sessionService.CancelSession(ex.Message);
                _sessionService.ResetToIdle();
                HasActiveSenderSession = false;
            }
        });
    }

    private void OnBatchCompleted(object? sender, EventArgs e)
    {
        MainThread.BeginInvokeOnMainThread(async () =>
        {
            if (_sessionService.CurrentSession.Role != SessionRole.Sender)
                return;

            _batchCompletedByReceiver = true;
            _sessionService.CompleteAndCloseSession();
            _sessionService.ResetToIdle();
            await _connectionService.DisconnectAsync();

            IsTransferring = false;
            HasActiveSenderSession = false;
            PreparedBatch = null;
            SelectedItems.Clear();
            NotifyBatchChanged();
            StatusMessage = "Transfer complete! Verified by receiver and session closed.";
        });
    }

    private void OnRemoteCancelled(object? sender, string reason)
    {
        MainThread.BeginInvokeOnMainThread(async () =>
        {
            // If all items were already sent and we were waiting for verification, treat graceful close as completion
            if ((_sessionService.CurrentSession.State == SessionState.Verifying ||
                 (_sessionService.CurrentSession.State == SessionState.Transferring && TransferProgress >= 0.999))
                && !_batchCompletedByReceiver)
            {
                _batchCompletedByReceiver = true;
                _sessionService.CompleteAndCloseSession();
                _sessionService.ResetToIdle();
                await _connectionService.DisconnectAsync();

                IsTransferring = false;
                HasActiveSenderSession = false;
                PreparedBatch = null;
                SelectedItems.Clear();
                NotifyBatchChanged();
                StatusMessage = "Transfer complete! Verified by receiver and session closed.";
                return;
            }

            _transferCts?.Cancel();
            await _connectionService.DisconnectAsync();

            if (_sessionService.CurrentSession.IsActive && _sessionService.CurrentSession.Role == SessionRole.Sender)
            {
                _sessionService.CancelSession(reason);
                _sessionService.ResetToIdle();
            }

            IsTransferring = false;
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

            AddItemsWithoutDuplicates(picked);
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

    private void AddItemsWithoutDuplicates(IEnumerable<TransferItem> items)
    {
        foreach (var item in items)
        {
            bool alreadyAdded = !string.IsNullOrWhiteSpace(item.FullPath) &&
                SelectedItems.Any(i => string.Equals(i.FullPath, item.FullPath, StringComparison.OrdinalIgnoreCase));

            if (!alreadyAdded)
                SelectedItems.Add(item);
        }

        PreparedBatch = null;
        NotifyBatchChanged();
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
            ValidationMessage = "A transfer is already in progress. Cancel it before starting a new one.";
            return;
        }

        if (IsEmpty)
        {
            PreparedBatch = null;
            ValidationMessage = "Please add at least one item to send.";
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
        _transferCts?.Cancel();
        await _connectionService.CancelSessionAsync("Cancelled by sender.");
        _sessionService.CancelSession("Cancelled by sender.");
        _sessionService.ResetToIdle();
        IsTransferring = false;
        HasActiveSenderSession = false;
        PreparedBatch = null;
        StatusMessage = "Transfer cancelled.";
    }

    private void NotifyBatchChanged()
    {
        OnPropertyChanged(nameof(ItemCount));
        OnPropertyChanged(nameof(TotalSizeBytes));
        OnPropertyChanged(nameof(FormattedTotalSize));
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowClearButton));
        OnPropertyChanged(nameof(ShowAddMoreButton));
        OnPropertyChanged(nameof(ItemCountLabel));
    }
}
