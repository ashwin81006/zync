using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Zync.Contracts.Enums;
using Zync.Contracts.Models;

namespace Zync.Client.Services;

public class PeerTransportService : IConnectionService, ITransferService
{
    private const int BufferSize = 262144; // 256 KB encrypted chunks
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int MaxFrameBytes = 4 * 1024 * 1024;
    private const long ProgressThrottleMs = 120;
    private const int StallTimeoutMs = 25000;
    private const int MaxTransferRetries = 3;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IStorageService _storageService;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, ReceivedItemResult> _verifiedItems = new();
    private readonly List<TransferItemMetadataDto> _expectedList = new();

    private TcpListener? _listener;
    private TcpClient? _client;
    private NetworkStream? _stream;
    private CancellationTokenSource? _sessionCts;
    private TaskCompletionSource<long>? _resumeOffsetTcs;

    private byte[]? _aesKey;
    private AesGcm? _aesGcm;
    private string _activeSessionId = string.Empty;
    private string _expectedToken = string.Empty;
    private string _transferSecret = string.Empty;
    private bool _isQrConsumed;
    private volatile bool _isClosingGracefully;
    private volatile bool _isTransferActive;
    private TaskCompletionSource<bool>? _peerClosedTcs;
    private int _activePort;
    private string _resumeToken = string.Empty;
    private IPAddress? _lastPeerIp;
    private int _lastPeerPort;
    private string _lastSessionToken = string.Empty;

    private long _expectedTotalBytes;
    private long _receivedBytesCompleted;
    private int _receivedItemCount;
    private Stopwatch? _receiveStopwatch;

    public bool IsConnected => _client?.Connected == true && _stream is not null;
    public string DefaultServerUrl { get; set; } = string.Empty;
    public string ActiveServerUrl { get; private set; } = string.Empty;

    public event EventHandler<string>? PeerPaired;
    public event EventHandler<BatchMetadataDto>? BatchApprovalRequested;
    public event EventHandler<TransferApprovedDto>? BatchApproved;
    public event EventHandler<UploadedItemDto>? ItemAvailable;
    public event EventHandler<TransferProgressDto>? ReceiveProgressChanged;
    public event EventHandler? BatchCompleted;
    public event EventHandler<string>? SessionCancelled;
    public event EventHandler<string>? PeerDisconnected;

    public PeerTransportService(IStorageService storageService)
    {
        _storageService = storageService;
    }

    public async Task<RemoteSessionCreated> CreateReceiverSessionAsync()
    {
        await DisconnectAsync();

        var localIp = DetectLocalIpv4();
        _listener = new TcpListener(IPAddress.Any, 0);
        _listener.Start(1);

        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        var serverUrl = $"tcp://{localIp}:{port}";

        _activeSessionId = Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        _expectedToken = GenerateSecureToken();
        _activePort = port;
        _resumeToken = _expectedToken;
        _isTransferActive = false;
        _transferSecret = string.Empty;
        try { _aesGcm?.Dispose(); } catch { }
        _aesGcm = null;
        _aesKey = null;
        _isQrConsumed = false;
        _isClosingGracefully = false;
        _peerClosedTcs = null;
        ActiveServerUrl = serverUrl;
        _sessionCts = new CancellationTokenSource();

        _ = Task.Run(() => AcceptReceiverConnectionAsync(_sessionCts.Token));

        return new RemoteSessionCreated(serverUrl, _activeSessionId, _expectedToken);
    }

    public async Task JoinAsSenderAsync(string serverUrl, string sessionId, string sessionToken)
    {
        await DisconnectAsync();

        if (!TryParseTcpEndpoint(serverUrl, out var ip, out int port))
            throw new InvalidOperationException("Invalid QR connection address.");

        var cleanToken = sessionToken.Trim();
        _isClosingGracefully = false;
        _activeSessionId = sessionId.Trim();
        ActiveServerUrl = serverUrl;
        _sessionCts = new CancellationTokenSource();

        _client = new TcpClient();
        ConfigureTcpClient(_client);
        using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await _client.ConnectAsync(ip, port, connectCts.Token);
        }
        catch (OperationCanceledException)
        {
            await DisconnectAsync();
            throw new TimeoutException($"Could not reach {ip}:{port}. Make sure both devices are on the same Wi-Fi.");
        }

        _stream = _client.GetStream();

        await WriteFrameDirectAsync(_stream, null, new PeerMessage
        {
            Kind = "JOIN",
            SessionId = _activeSessionId,
            SessionToken = cleanToken
        }, _sessionCts.Token);

        var reply = await ReadMessageFrameAsync(_stream, null, _sessionCts.Token);
        if (reply is null)
            throw new IOException("Receiver closed the connection.");

        if (reply.Kind == "ERROR")
            throw new InvalidOperationException(reply.Message ?? "Unable to join session.");

        if (reply.Kind != "PAIRED")
            throw new InvalidOperationException("Unexpected response from receiver.");

        // Derive shared AES-256-GCM key from the one-time QR token
        _aesKey = DeriveAesKey(cleanToken);
        _aesGcm?.Dispose();
        _aesGcm = new AesGcm(_aesKey, TagSize);

        _lastPeerIp = ip;
        _lastPeerPort = port;
        _lastSessionToken = cleanToken;

        _ = Task.Run(() => SenderReceiveLoopAsync(_sessionCts.Token));
    }

    public async Task SubmitBatchAsync(BatchMetadataDto batch)
    {
        EnsureConnected();
        await SendControlFrameAsync(new PeerMessage
        {
            Kind = "SUBMIT_BATCH",
            Batch = batch
        }, _sessionCts?.Token ?? CancellationToken.None);
    }

    public async Task<TransferApprovedDto> ApproveBatchAsync()
    {
        EnsureConnected();
        _isTransferActive = true;
#if ANDROID
        Platforms.Android.ZyncTransferForegroundService.Start("Receiving encrypted files...");
#endif
        _transferSecret = GenerateSecureToken();
        var approved = new TransferApprovedDto(_activeSessionId, _transferSecret);

        await SendControlFrameAsync(new PeerMessage
        {
            Kind = "APPROVED",
            Approved = approved
        }, _sessionCts?.Token ?? CancellationToken.None);

        return approved;
    }

    public Task NotifyItemUploadedAsync(UploadedItemDto item) => Task.CompletedTask;

    public async Task ConfirmBatchCompletedAsync()
    {
        _isClosingGracefully = true;
        _isTransferActive = false;
#if ANDROID
        Platforms.Android.ZyncTransferForegroundService.Stop();
#endif
        var peerClosed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _peerClosedTcs = peerClosed;

        if (IsConnected)
        {
            try
            {
                await SendControlFrameAsync(new PeerMessage { Kind = "BATCH_COMPLETED" }, CancellationToken.None);
                await Task.WhenAny(peerClosed.Task, Task.Delay(1500));
            }
            catch
            {
                // Best-effort flush before closing
            }
        }

        await DisconnectAsync();
    }

    public async Task RejectBatchAsync(string? reason = null)
    {
        await CancelSessionAsync(reason ?? "Batch declined by receiver.");
    }

    public async Task CancelSessionAsync(string? reason = null)
    {
        _isClosingGracefully = true;
        _isTransferActive = false;
#if ANDROID
        Platforms.Android.ZyncTransferForegroundService.Stop();
#endif

        if (IsConnected)
        {
            try
            {
                await SendControlFrameAsync(new PeerMessage
                {
                    Kind = "CANCELLED",
                    Message = reason ?? "Session cancelled."
                }, CancellationToken.None);
            }
            catch
            {
                // Ignore send errors while cancelling
            }
        }

        await DisconnectAsync();
    }

    public async Task DisconnectAsync()
    {
        _isClosingGracefully = true;
        _isTransferActive = false;
#if ANDROID
        Platforms.Android.ZyncTransferForegroundService.Stop();
#endif
        try { _sessionCts?.Cancel(); } catch { }
        try { _resumeOffsetTcs?.TrySetCanceled(); } catch { }
        _resumeOffsetTcs = null;
        try { _peerClosedTcs?.TrySetResult(true); } catch { }
        _peerClosedTcs = null;

        try { _listener?.Stop(); } catch { }
        _listener = null;

        try { _stream?.Dispose(); } catch { }
        _stream = null;

        try { _client?.Dispose(); } catch { }
        _client = null;

        _sessionCts?.Dispose();
        _sessionCts = null;

        try { _aesGcm?.Dispose(); } catch { }
        _aesGcm = null;
        _aesKey = null;
        _expectedToken = string.Empty;
        _resumeToken = string.Empty;
        _transferSecret = string.Empty;
        _verifiedItems.Clear();
        _expectedList.Clear();
        _expectedTotalBytes = 0;
        _receivedBytesCompleted = 0;
        _receivedItemCount = 0;
        _receiveStopwatch = null;
        ActiveServerUrl = string.Empty;

        await Task.CompletedTask;
    }

    public async Task SendBatchAsync(
        string serverUrl,
        string sessionId,
        string transferSecret,
        TransferBatch batch,
        IProgress<TransferProgressDto>? progress = null,
        CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        _isTransferActive = true;
#if ANDROID
        Platforms.Android.ZyncTransferForegroundService.Start("Sending encrypted files...");
#endif

        long totalBatchBytes = Math.Max(batch.TotalSizeBytes, 1);
        long completedBytesBeforeItem = 0;
        var sw = Stopwatch.StartNew();
        long lastReportMs = -ProgressThrottleMs;

        try
        {
            for (int i = 0; i < batch.Items.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = batch.Items[i];

                for (int attempt = 0; ; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        if (item.Type is TransferItemType.Link or TransferItemType.Text)
                        {
                            var utf8Bytes = Encoding.UTF8.GetBytes(item.TextContent);
                            var hashHex = Convert.ToHexString(SHA256.HashData(utf8Bytes));

                            await SendControlFrameAsync(new PeerMessage
                            {
                                Kind = "ITEM_TEXT",
                                ItemId = item.Id,
                                SizeBytes = item.SizeBytes,
                                Sha256Hex = hashHex
                            }, cancellationToken).ConfigureAwait(false);

                            completedBytesBeforeItem += item.SizeBytes;
                            double speed = completedBytesBeforeItem / Math.Max(sw.Elapsed.TotalSeconds, 0.001);
                            progress?.Report(new TransferProgressDto(
                                i + 1,
                                batch.ItemCount,
                                item.DisplayTitle,
                                completedBytesBeforeItem,
                                totalBatchBytes,
                                speed));
                        }
                        else
                        {
                            completedBytesBeforeItem = await SendBinaryItemWithStallGuardAsync(
                                item,
                                i,
                                batch.ItemCount,
                                totalBatchBytes,
                                completedBytesBeforeItem,
                                sw,
                                () => lastReportMs,
                                ms => lastReportMs = ms,
                                progress,
                                cancellationToken).ConfigureAwait(false);
                        }

                        break;
                    }
                    catch (Exception ex) when (IsTransientTransferFailure(ex, cancellationToken) && attempt < MaxTransferRetries)
                    {
                        progress?.Report(new TransferProgressDto(
                            i + 1,
                            batch.ItemCount,
                            $"Retrying {item.DisplayTitle} ({attempt + 1}/{MaxTransferRetries})...",
                            completedBytesBeforeItem,
                            totalBatchBytes,
                            0));

                        await WaitForNetworkAndReconnectSenderAsync(attempt, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }
        finally
        {
            _isTransferActive = false;
        }
    }

    private async Task<long> SendBinaryItemWithStallGuardAsync(
        TransferItem item,
        int itemIndex,
        int totalItems,
        long totalBatchBytes,
        long completedBytesBeforeItem,
        Stopwatch sw,
        Func<long> getLastReportMs,
        Action<long> setLastReportMs,
        IProgress<TransferProgressDto>? progress,
        CancellationToken cancellationToken)
    {
        var (fileStream, exactLength) = OpenItemReadStream(item);
        await using (fileStream)
        {
            _resumeOffsetTcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var startCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                startCts.CancelAfter(StallTimeoutMs);
                await SendControlFrameAsync(new PeerMessage
                {
                    Kind = "ITEM_START",
                    ItemId = item.Id,
                    SizeBytes = exactLength
                }, startCts.Token).ConfigureAwait(false);

                long resumeOffset = await _resumeOffsetTcs.Task.WaitAsync(startCts.Token).ConfigureAwait(false);
                if (resumeOffset < 0 || resumeOffset >= exactLength)
                    resumeOffset = 0;

                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
                try
                {
                    if (resumeOffset > 0)
                    {
                        long remainingPrefix = resumeOffset;
                        while (remainingPrefix > 0)
                        {
                            int toRead = (int)Math.Min(BufferSize, remainingPrefix);
                            int read = await fileStream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                            if (read == 0)
                                break;
                            hasher.AppendData(buffer, 0, read);
                            remainingPrefix -= read;
                        }
                    }

                    long sentForThisItem = resumeOffset;
                    long bytesTransferredThisSession = 0;

                    await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        int bytesRead;
                        while ((bytesRead = await fileStream.ReadAsync(buffer.AsMemory(0, BufferSize), cancellationToken).ConfigureAwait(false)) > 0)
                        {
                            using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                            chunkCts.CancelAfter(StallTimeoutMs);

                            await WriteEncryptedBytesAsync(_stream!, _aesKey, _aesGcm, buffer.AsMemory(0, bytesRead), chunkCts.Token).ConfigureAwait(false);
                            hasher.AppendData(buffer, 0, bytesRead);
                            sentForThisItem += bytesRead;
                            bytesTransferredThisSession += bytesRead;

                            long nowMs = sw.ElapsedMilliseconds;
                            if (nowMs - getLastReportMs() >= ProgressThrottleMs || sentForThisItem == exactLength)
                            {
                                setLastReportMs(nowMs);
                                long totalReported = completedBytesBeforeItem + sentForThisItem;
                                double speed = bytesTransferredThisSession / Math.Max(sw.Elapsed.TotalSeconds, 0.001);
                                progress?.Report(new TransferProgressDto(
                                    itemIndex + 1,
                                    totalItems,
                                    item.FileName,
                                    totalReported,
                                    totalBatchBytes,
                                    speed));
                            }
                        }

                        var sha256Hex = Convert.ToHexString(hasher.GetHashAndReset());

                        using var endCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        endCts.CancelAfter(StallTimeoutMs);
                        var endBytes = JsonSerializer.SerializeToUtf8Bytes(new PeerMessage
                        {
                            Kind = "ITEM_END",
                            ItemId = item.Id,
                            SizeBytes = exactLength,
                            Sha256Hex = sha256Hex
                        }, JsonOptions);
                        await WriteEncryptedBytesAsync(_stream!, _aesKey, _aesGcm, endBytes, endCts.Token).ConfigureAwait(false);
                        await _stream!.FlushAsync(endCts.Token).ConfigureAwait(false);

                        return completedBytesBeforeItem + exactLength;
                    }
                    finally
                    {
                        _writeLock.Release();
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
        }
    }

    private static bool IsTransientTransferFailure(Exception ex, CancellationToken userCt)
    {
        if (userCt.IsCancellationRequested)
            return false;

        return ex is IOException or SocketException or TimeoutException or OperationCanceledException;
    }

    private async Task WaitForNetworkAndReconnectSenderAsync(int attempt, CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(1.5 * (attempt + 1)), ct).ConfigureAwait(false);

        // If Wi-Fi dropped briefly, wait up to 5 seconds for it to come back before failing
        for (int wait = 0; wait < 10 && Connectivity.Current.NetworkAccess == NetworkAccess.None; wait++)
        {
            await Task.Delay(500, ct).ConfigureAwait(false);
        }

        if (Connectivity.Current.NetworkAccess == NetworkAccess.None)
            throw new IOException("Network connection lost.");

        if (_lastPeerIp is null || _lastPeerPort <= 0 || string.IsNullOrEmpty(_lastSessionToken))
            throw new IOException("Cannot reconnect: missing peer endpoint.");

        try { _stream?.Dispose(); } catch { }
        try { _client?.Dispose(); } catch { }

        var client = new TcpClient();
        ConfigureTcpClient(client);
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(8));
        await client.ConnectAsync(_lastPeerIp, _lastPeerPort, connectCts.Token).ConfigureAwait(false);

        var stream = client.GetStream();
        await WriteFrameDirectAsync(stream, null, new PeerMessage
        {
            Kind = "REJOIN",
            SessionId = _activeSessionId,
            SessionToken = _lastSessionToken
        }, connectCts.Token).ConfigureAwait(false);

        var reply = await ReadMessageFrameAsync(stream, null, connectCts.Token).ConfigureAwait(false);
        if (reply?.Kind != "PAIRED")
        {
            client.Dispose();
            throw new IOException(reply?.Message ?? "Receiver did not accept reconnect.");
        }

        _client = client;
        _stream = stream;
        _ = Task.Run(() => SenderReceiveLoopAsync(_sessionCts?.Token ?? CancellationToken.None));
    }

    public Task<ReceivedItemResult> ReceiveItemAsync(
        string serverUrl,
        string sessionId,
        string transferSecret,
        TransferItemMetadataDto metadata,
        UploadedItemDto uploaded,
        IProgress<long>? bytesProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (_verifiedItems.TryRemove(uploaded.ItemId, out var result))
            return Task.FromResult(result);

        throw new InvalidOperationException($"Item '{metadata.DisplayTitle}' was not found in verified buffer.");
    }

    private async Task AcceptReceiverConnectionAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _listener is not null)
            {
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                ConfigureTcpClient(client);
                var stream = client.GetStream();

                var joinMsg = await ReadMessageFrameAsync(stream, null, ct);
                if (joinMsg is null || joinMsg.Kind != "JOIN" ||
                    !string.Equals(joinMsg.SessionId, _activeSessionId, StringComparison.Ordinal) ||
                    _isQrConsumed ||
                    !ConstantTimeEquals(_expectedToken, joinMsg.SessionToken ?? string.Empty))
                {
                    try
                    {
                        await WriteFrameDirectAsync(stream, null, new PeerMessage
                        {
                            Kind = "ERROR",
                            Message = _isQrConsumed ? "This QR code has already been used." : "Invalid session credentials."
                        }, ct);
                    }
                    catch { }

                    client.Dispose();
                    continue;
                }

                // Derive AES-256-GCM key before clearing token
                _aesKey = DeriveAesKey(_expectedToken);
                _aesGcm?.Dispose();
                _aesGcm = new AesGcm(_aesKey, TagSize);
                _isQrConsumed = true;
                _expectedToken = string.Empty;
                _client = client;
                _stream = stream;

                try { _listener.Stop(); } catch { }
                _listener = null;

                await WriteFrameDirectAsync(_stream, null, new PeerMessage { Kind = "PAIRED", SessionId = _activeSessionId }, ct);
                PeerPaired?.Invoke(this, _activeSessionId);

                await ReceiverReceiveLoopAsync(ct);
                break;
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            if (!_isClosingGracefully)
                PeerDisconnected?.Invoke(this, ex.Message);
        }
    }

    private async Task ReceiverReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                while (!ct.IsCancellationRequested && _stream is not null)
                {
                    var msg = await ReadMessageFrameAsync(_stream, _aesKey, ct).ConfigureAwait(false);
                    if (msg is null)
                    {
                        _peerClosedTcs?.TrySetResult(true);
                        if (_isTransferActive && !_isClosingGracefully && _receivedItemCount < _expectedList.Count)
                            throw new EndOfStreamException("Sender connection dropped.");

                        if (!_isClosingGracefully)
                            PeerDisconnected?.Invoke(this, "Sender disconnected.");
                        return;
                    }

                    switch (msg.Kind)
                    {
                        case "SUBMIT_BATCH":
                            if (msg.Batch is not null)
                            {
                                _expectedList.Clear();
                                _expectedList.AddRange(msg.Batch.Items);
                                _expectedTotalBytes = Math.Max(msg.Batch.TotalSizeBytes, 1);
                                _receivedBytesCompleted = 0;
                                _receivedItemCount = 0;
                                _receiveStopwatch = null;

                                BatchApprovalRequested?.Invoke(this, msg.Batch);
                            }
                            break;

                        case "ITEM_TEXT":
                            var textMeta = _expectedList.FirstOrDefault(i => i.Id == msg.ItemId);
                            if (textMeta is not null)
                            {
                                _receiveStopwatch ??= Stopwatch.StartNew();
                                var utf8Bytes = Encoding.UTF8.GetBytes(textMeta.TextContent);
                                var actualHash = Convert.ToHexString(SHA256.HashData(utf8Bytes));
                                if (!string.Equals(actualHash, msg.Sha256Hex, StringComparison.OrdinalIgnoreCase))
                                    throw new InvalidDataException($"Integrity check failed for '{textMeta.DisplayTitle}'.");

                                _receivedItemCount++;
                                _receivedBytesCompleted += msg.SizeBytes;
                                double speed = _receivedBytesCompleted / Math.Max(_receiveStopwatch.Elapsed.TotalSeconds, 0.001);
                                ReceiveProgressChanged?.Invoke(this, new TransferProgressDto(
                                    _receivedItemCount,
                                    _expectedList.Count,
                                    textMeta.DisplayTitle,
                                    _receivedBytesCompleted,
                                    _expectedTotalBytes,
                                    speed));

                                _verifiedItems[textMeta.Id] = new ReceivedItemResult(
                                    textMeta.Id,
                                    textMeta.Type,
                                    textMeta.DisplayTitle,
                                    textMeta.DisplaySubtitle,
                                    textMeta.BadgeLabel,
                                    SavedFilePath: null,
                                    TextContent: textMeta.TextContent);

                                ItemAvailable?.Invoke(this, new UploadedItemDto(textMeta.Id, actualHash, msg.SizeBytes));
                            }
                            break;

                        case "ITEM_START":
                            await HandleIncomingBinaryItemAsync(msg.ItemId, msg.SizeBytes, ct).ConfigureAwait(false);
                            break;

                        case "CANCELLED":
                            SessionCancelled?.Invoke(this, msg.Message ?? "Cancelled by sender.");
                            return;
                    }
                }
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (!_isClosingGracefully && _isTransferActive && _receivedItemCount < _expectedList.Count &&
                                       (ex is IOException or SocketException or TimeoutException))
            {
                bool rejoined = await WaitForSenderRejoinAsync(ct).ConfigureAwait(false);
                if (!rejoined)
                {
                    if (!_isClosingGracefully)
                        PeerDisconnected?.Invoke(this, "Sender disconnected.");
                    return;
                }
            }
            catch (Exception ex)
            {
                if (!_isClosingGracefully)
                    PeerDisconnected?.Invoke(this, ex.Message);
                return;
            }
        }
    }

    private async Task<bool> WaitForSenderRejoinAsync(CancellationToken ct)
    {
        if (_activePort <= 0 || string.IsNullOrEmpty(_resumeToken))
            return false;

        try { _stream?.Dispose(); } catch { }
        _stream = null;
        try { _client?.Dispose(); } catch { }
        _client = null;

        TcpListener? rejoinListener = null;
        try
        {
            rejoinListener = new TcpListener(IPAddress.Any, _activePort);
            rejoinListener.Start(1);

            using var rejoinCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            rejoinCts.CancelAfter(TimeSpan.FromSeconds(30));

            while (!rejoinCts.IsCancellationRequested)
            {
                var client = await rejoinListener.AcceptTcpClientAsync(rejoinCts.Token).ConfigureAwait(false);
                ConfigureTcpClient(client);
                var stream = client.GetStream();

                var msg = await ReadMessageFrameAsync(stream, null, rejoinCts.Token).ConfigureAwait(false);
                if (msg is { Kind: "REJOIN" } &&
                    string.Equals(msg.SessionId, _activeSessionId, StringComparison.Ordinal) &&
                    ConstantTimeEquals(_resumeToken, msg.SessionToken ?? string.Empty))
                {
                    _client = client;
                    _stream = stream;
                    await WriteFrameDirectAsync(_stream, null, new PeerMessage { Kind = "PAIRED", SessionId = _activeSessionId }, rejoinCts.Token).ConfigureAwait(false);
                    return true;
                }

                client.Dispose();
            }
        }
        catch
        {
            // Timed out or cancelled
        }
        finally
        {
            try { rejoinListener?.Stop(); } catch { }
        }

        return false;
    }

    private async Task HandleIncomingBinaryItemAsync(Guid itemId, long sizeBytes, CancellationToken ct)
    {
        var metadata = _expectedList.FirstOrDefault(i => i.Id == itemId);
        if (metadata is null)
            throw new InvalidOperationException("Unexpected item received.");

        _receiveStopwatch ??= Stopwatch.StartNew();
        long lastReportMs = -ProgressThrottleMs;
        int itemIndex = _receivedItemCount + 1;

        var resumePath = _storageService.GetResumeTempPath(metadata.FileName, sizeBytes);
        long resumeOffset = 0;

        if (File.Exists(resumePath))
        {
            long existingLen = new FileInfo(resumePath).Length;
            if (existingLen > 0 && existingLen < sizeBytes)
                resumeOffset = existingLen;
            else
                _storageService.DeleteIfExists(resumePath);
        }

        // Send encrypted ITEM_OFFSET acknowledgement so sender can seek & resume
        await SendControlFrameAsync(new PeerMessage
        {
            Kind = "ITEM_OFFSET",
            ItemId = itemId,
            SizeBytes = resumeOffset
        }, ct);

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        // Hash existing prefix if resuming
        if (resumeOffset > 0)
        {
            await using var existingStream = new FileStream(resumePath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true);
            var prefixBuf = new byte[BufferSize];
            long remainingPrefix = resumeOffset;
            while (remainingPrefix > 0)
            {
                int toRead = (int)Math.Min(prefixBuf.Length, remainingPrefix);
                int read = await existingStream.ReadAsync(prefixBuf.AsMemory(0, toRead), ct);
                if (read == 0)
                    break;
                hasher.AppendData(prefixBuf, 0, read);
                remainingPrefix -= read;
            }
        }

        long receivedForItem = resumeOffset;
        long bytesDownloadedThisSession = 0;
        var chunkBuffer = ArrayPool<byte>.Shared.Rent(BufferSize);

        try
        {
            await using (var appendStream = new FileStream(
                resumePath,
                resumeOffset > 0 ? FileMode.Append : FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                BufferSize,
                useAsync: true))
            {
                while (receivedForItem < sizeBytes)
                {
                    int chunkLen = await ReadEncryptedChunkAsync(_stream!, _aesKey, _aesGcm, chunkBuffer, ct).ConfigureAwait(false);
                    if (chunkLen < 0)
                        throw new EndOfStreamException("Connection closed during file transfer.");

                    await appendStream.WriteAsync(chunkBuffer.AsMemory(0, chunkLen), ct).ConfigureAwait(false);
                    hasher.AppendData(chunkBuffer, 0, chunkLen);
                    receivedForItem += chunkLen;
                    bytesDownloadedThisSession += chunkLen;

                    long nowMs = _receiveStopwatch.ElapsedMilliseconds;
                    if (nowMs - lastReportMs >= ProgressThrottleMs || receivedForItem >= sizeBytes)
                    {
                        lastReportMs = nowMs;
                        long totalReported = _receivedBytesCompleted + receivedForItem;
                        double speed = bytesDownloadedThisSession / Math.Max(_receiveStopwatch.Elapsed.TotalSeconds, 0.001);
                        ReceiveProgressChanged?.Invoke(this, new TransferProgressDto(
                            itemIndex,
                            _expectedList.Count,
                            metadata.DisplayTitle,
                            totalReported,
                            _expectedTotalBytes,
                            speed));
                    }
                }

                await appendStream.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunkBuffer);
        }

        var endMsg = await ReadMessageFrameAsync(_stream!, _aesKey, ct);
        if (endMsg is null || endMsg.Kind != "ITEM_END" || endMsg.ItemId != itemId)
            throw new InvalidDataException("Missing item verification frame.");

        var actualHash = Convert.ToHexString(hasher.GetHashAndReset());
        if (!string.Equals(actualHash, endMsg.Sha256Hex, StringComparison.OrdinalIgnoreCase))
        {
            _storageService.DeleteIfExists(resumePath);
            throw new InvalidDataException($"SHA-256 verification failed for '{metadata.FileName}'.");
        }

        var savedPath = _storageService.MoveTempToReceivedFolder(resumePath, metadata.FileName, metadata.Type);

        _receivedItemCount++;
        _receivedBytesCompleted += sizeBytes;

        _verifiedItems[itemId] = new ReceivedItemResult(
            metadata.Id,
            metadata.Type,
            metadata.DisplayTitle,
            $"Saved · {TransferItem.FormatBytes(sizeBytes)}",
            metadata.BadgeLabel,
            SavedFilePath: savedPath,
            TextContent: null);

        ItemAvailable?.Invoke(this, new UploadedItemDto(itemId, actualHash, sizeBytes));
    }

    private async Task SenderReceiveLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _stream is not null)
            {
                var msg = await ReadMessageFrameAsync(_stream, _aesKey, ct);
                if (msg is null)
                {
                    if (!_isClosingGracefully)
                        PeerDisconnected?.Invoke(this, "Receiver disconnected.");
                    break;
                }

                switch (msg.Kind)
                {
                    case "APPROVED":
                        if (msg.Approved is not null)
                            BatchApproved?.Invoke(this, msg.Approved);
                        break;

                    case "ITEM_OFFSET":
                        _resumeOffsetTcs?.TrySetResult(msg.SizeBytes);
                        break;

                    case "BATCH_COMPLETED":
                        BatchCompleted?.Invoke(this, EventArgs.Empty);
                        return;

                    case "CANCELLED":
                        _resumeOffsetTcs?.TrySetCanceled(ct);
                        SessionCancelled?.Invoke(this, msg.Message ?? "Cancelled by receiver.");
                        return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            _resumeOffsetTcs?.TrySetException(ex);
            if (!_isClosingGracefully)
                PeerDisconnected?.Invoke(this, ex.Message);
        }
    }

    private async Task SendControlFrameAsync(PeerMessage message, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_stream is null)
                throw new InvalidOperationException("Not connected to peer.");

            await WriteFrameDirectAsync(_stream, _aesKey, _aesGcm, message, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task WriteFrameDirectAsync(NetworkStream stream, byte[]? aesKey, PeerMessage message, CancellationToken ct)
        => await WriteFrameDirectAsync(stream, aesKey, null, message, ct).ConfigureAwait(false);

    private static async Task WriteFrameDirectAsync(NetworkStream stream, byte[]? aesKey, AesGcm? aesGcm, PeerMessage message, CancellationToken ct)
    {
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        await WriteEncryptedBytesAsync(stream, aesKey, aesGcm, jsonBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task WriteEncryptedBytesAsync(NetworkStream stream, byte[]? aesKey, AesGcm? aesGcm, ReadOnlyMemory<byte> plaintext, CancellationToken ct)
    {
        if (aesKey is null)
        {
            int totalPlainFrame = 4 + plaintext.Length;
            byte[] plainBuf = ArrayPool<byte>.Shared.Rent(totalPlainFrame);
            try
            {
                BinaryPrimitives.WriteInt32BigEndian(plainBuf.AsSpan(0, 4), plaintext.Length);
                plaintext.Span.CopyTo(plainBuf.AsSpan(4));
                await stream.WriteAsync(plainBuf.AsMemory(0, totalPlainFrame), ct).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(plainBuf);
            }
            return;
        }

        int frameLen = NonceSize + TagSize + plaintext.Length;
        int totalFrameBytes = 4 + frameLen;
        byte[] frameBuf = ArrayPool<byte>.Shared.Rent(totalFrameBytes);
        try
        {
            BinaryPrimitives.WriteInt32BigEndian(frameBuf.AsSpan(0, 4), frameLen);
            var nonceSpan = frameBuf.AsSpan(4, NonceSize);
            var tagSpan = frameBuf.AsSpan(4 + NonceSize, TagSize);
            var cipherSpan = frameBuf.AsSpan(4 + NonceSize + TagSize, plaintext.Length);

            RandomNumberGenerator.Fill(nonceSpan);

            if (aesGcm is not null)
            {
                aesGcm.Encrypt(nonceSpan, plaintext.Span, cipherSpan, tagSpan);
            }
            else
            {
                using var tempAes = new AesGcm(aesKey, TagSize);
                tempAes.Encrypt(nonceSpan, plaintext.Span, cipherSpan, tagSpan);
            }

            await stream.WriteAsync(frameBuf.AsMemory(0, totalFrameBytes), ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frameBuf);
        }
    }

    private static Task<PeerMessage?> ReadMessageFrameAsync(NetworkStream stream, byte[]? aesKey, CancellationToken ct)
        => ReadMessageFrameAsync(stream, aesKey, null, ct);

    private static async Task<PeerMessage?> ReadMessageFrameAsync(NetworkStream stream, byte[]? aesKey, AesGcm? aesGcm, CancellationToken ct)
    {
        var bytes = await ReadEncryptedBytesAsync(stream, aesKey, aesGcm, ct).ConfigureAwait(false);
        if (bytes is null)
            return null;

        return JsonSerializer.Deserialize<PeerMessage>(bytes, JsonOptions);
    }

    private static async Task<byte[]?> ReadEncryptedBytesAsync(NetworkStream stream, byte[]? aesKey, AesGcm? aesGcm, CancellationToken ct)
    {
        byte[] lengthPrefix = ArrayPool<byte>.Shared.Rent(4);
        int length;
        try
        {
            if (!await ReadExactAsync(stream, lengthPrefix.AsMemory(0, 4), ct).ConfigureAwait(false))
                return null;
            length = BinaryPrimitives.ReadInt32BigEndian(lengthPrefix.AsSpan(0, 4));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(lengthPrefix);
        }

        if (length <= 0 || length > MaxFrameBytes)
            throw new InvalidDataException($"Invalid frame size ({length} bytes).");

        byte[] payload = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            if (!await ReadExactAsync(stream, payload.AsMemory(0, length), ct).ConfigureAwait(false))
                return null;

            if (aesKey is null)
            {
                var result = new byte[length];
                payload.AsSpan(0, length).CopyTo(result);
                return result;
            }

            if (length < NonceSize + TagSize)
                throw new InvalidDataException("Encrypted frame is truncated.");

            var nonce = payload.AsSpan(0, NonceSize);
            var tag = payload.AsSpan(NonceSize, TagSize);
            var cipher = payload.AsSpan(NonceSize + TagSize, length - NonceSize - TagSize);
            var plaintext = new byte[cipher.Length];

            if (aesGcm is not null)
            {
                aesGcm.Decrypt(nonce, cipher, tag, plaintext);
            }
            else
            {
                using var tempAes = new AesGcm(aesKey, TagSize);
                tempAes.Decrypt(nonce, cipher, tag, plaintext);
            }

            return plaintext;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payload);
        }
    }

    private static async Task<int> ReadEncryptedChunkAsync(
        NetworkStream stream,
        byte[]? aesKey,
        AesGcm? aesGcm,
        byte[] destinationBuffer,
        CancellationToken ct)
    {
        byte[] lengthPrefix = ArrayPool<byte>.Shared.Rent(4);
        int length;
        try
        {
            if (!await ReadExactAsync(stream, lengthPrefix.AsMemory(0, 4), ct).ConfigureAwait(false))
                return -1;
            length = BinaryPrimitives.ReadInt32BigEndian(lengthPrefix.AsSpan(0, 4));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(lengthPrefix);
        }

        if (length <= 0 || length > MaxFrameBytes)
            throw new InvalidDataException($"Invalid frame size ({length} bytes).");

        byte[] payload = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            if (!await ReadExactAsync(stream, payload.AsMemory(0, length), ct).ConfigureAwait(false))
                return -1;

            if (aesKey is null)
            {
                if (length > destinationBuffer.Length)
                    throw new InvalidDataException("Chunk exceeds buffer size.");
                payload.AsSpan(0, length).CopyTo(destinationBuffer);
                return length;
            }

            if (length < NonceSize + TagSize)
                throw new InvalidDataException("Encrypted frame is truncated.");

            int cipherLen = length - NonceSize - TagSize;
            if (cipherLen > destinationBuffer.Length)
                throw new InvalidDataException("Decrypted chunk exceeds buffer size.");

            var nonce = payload.AsSpan(0, NonceSize);
            var tag = payload.AsSpan(NonceSize, TagSize);
            var cipher = payload.AsSpan(NonceSize + TagSize, cipherLen);
            var plaintextDest = destinationBuffer.AsSpan(0, cipherLen);

            if (aesGcm is not null)
            {
                aesGcm.Decrypt(nonce, cipher, tag, plaintextDest);
            }
            else
            {
                using var tempAes = new AesGcm(aesKey, TagSize);
                tempAes.Decrypt(nonce, cipher, tag, plaintextDest);
            }

            return cipherLen;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payload);
        }
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, Memory<byte> buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.Slice(offset), ct).ConfigureAwait(false);
            if (read == 0)
                return false;
            offset += read;
        }
        return true;
    }

    private static (Stream Stream, long Length) OpenItemReadStream(TransferItem item)
    {
        if (string.IsNullOrWhiteSpace(item.FullPath))
            throw new FileNotFoundException($"File not found: {item.FileName}", item.FullPath);

#if ANDROID
        if (item.FullPath.StartsWith("content://", StringComparison.OrdinalIgnoreCase))
        {
            var uri = Android.Net.Uri.Parse(item.FullPath)
                ?? throw new FileNotFoundException($"Invalid content URI: {item.FileName}", item.FullPath);
            var resolver = Platform.AppContext.ContentResolver
                ?? throw new InvalidOperationException("Android ContentResolver is unavailable.");

            long length = item.SizeBytes;
            if (length <= 0)
            {
                using var afd = resolver.OpenAssetFileDescriptor(uri, "r");
                if (afd is not null && afd.Length > 0)
                    length = afd.Length;
            }

            var contentStream = resolver.OpenInputStream(uri)
                ?? throw new FileNotFoundException($"Unable to open file: {item.FileName}", item.FullPath);

            if (length <= 0 && contentStream.CanSeek)
                length = contentStream.Length;

            return (contentStream, length);
        }
#endif

        if (!File.Exists(item.FullPath))
            throw new FileNotFoundException($"File not found: {item.FileName}", item.FullPath);

        var fileStream = new FileStream(
            item.FullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            BufferSize,
            useAsync: true);

        return (fileStream, fileStream.Length);
    }

    private static void ConfigureTcpClient(TcpClient client)
    {
        client.NoDelay = true;
        client.SendBufferSize = 512 * 1024;
        client.ReceiveBufferSize = 512 * 1024;
        try
        {
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        }
        catch
        {
            // KeepAlive is best-effort across platforms
        }
    }

    private void EnsureConnected()
    {
        if (!IsConnected)
            throw new InvalidOperationException("Not connected to peer.");
    }

    private static byte[] DeriveAesKey(string sessionToken)
        => SHA256.HashData(Encoding.UTF8.GetBytes(sessionToken));

    private static bool TryParseTcpEndpoint(string serverUrl, out IPAddress ip, out int port)
    {
        ip = IPAddress.None;
        port = 0;

        if (string.IsNullOrWhiteSpace(serverUrl))
            return false;

        if (!Uri.TryCreate(serverUrl.Trim(), UriKind.Absolute, out var uri))
            return false;

        if (!IPAddress.TryParse(uri.Host, out var parsedIp))
            return false;

        ip = parsedIp;
        port = uri.Port;
        return port > 0;
    }

    private static string DetectLocalIpv4()
    {
        try
        {
            var candidates = new List<(int Priority, string Ip)>();

            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                    continue;

                var props = ni.GetIPProperties();
                bool hasGateway = false;
                if (OperatingSystem.IsWindows() || OperatingSystem.IsMacCatalyst())
                {
                    hasGateway = props.GatewayAddresses.Any(g =>
                        g.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(g.Address) &&
                        !g.Address.Equals(IPAddress.Any));
                }

                foreach (var addr in props.UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork ||
                        IPAddress.IsLoopback(addr.Address))
                        continue;

                    byte[] bytes = addr.Address.GetAddressBytes();
                    if (bytes[0] == 169 && bytes[1] == 254)
                        continue;

                    int priority = 0;
                    if (hasGateway) priority += 10;
                    if (ni.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet)
                        priority += 5;

                    candidates.Add((priority, addr.Address.ToString()));
                }
            }

            var best = candidates.OrderByDescending(c => c.Priority).FirstOrDefault();
            if (!string.IsNullOrEmpty(best.Ip))
                return best.Ip;
        }
        catch
        {
            // Fallback below
        }

        return "127.0.0.1";
    }

    private static bool ConstantTimeEquals(string a, string b)
    {
        var aBytes = Encoding.UTF8.GetBytes(a);
        var bBytes = Encoding.UTF8.GetBytes(b);
        return aBytes.Length == bBytes.Length && CryptographicOperations.FixedTimeEquals(aBytes, bBytes);
    }

    private static string GenerateSecureToken()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private sealed class PeerMessage
    {
        public string Kind { get; init; } = string.Empty;
        public string? SessionId { get; init; }
        public string? SessionToken { get; init; }
        public string? Message { get; init; }
        public BatchMetadataDto? Batch { get; init; }
        public TransferApprovedDto? Approved { get; init; }
        public Guid ItemId { get; init; }
        public long SizeBytes { get; init; }
        public string? Sha256Hex { get; init; }
    }
}
