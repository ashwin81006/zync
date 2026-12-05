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
    private string _activeSessionId = string.Empty;
    private string _expectedToken = string.Empty;
    private string _transferSecret = string.Empty;
    private bool _isQrConsumed;
    private volatile bool _isClosingGracefully;
    private TaskCompletionSource<bool>? _peerClosedTcs;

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
        _transferSecret = string.Empty;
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

        _client = new TcpClient { NoDelay = true };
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

        _aesKey = null;
        _expectedToken = string.Empty;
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

        long totalBatchBytes = Math.Max(batch.TotalSizeBytes, 1);
        long completedBytesBeforeItem = 0;
        var sw = Stopwatch.StartNew();
        long lastReportMs = -ProgressThrottleMs;

        for (int i = 0; i < batch.Items.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = batch.Items[i];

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
                }, cancellationToken);

                completedBytesBeforeItem += item.SizeBytes;
                double speed = completedBytesBeforeItem / Math.Max(sw.Elapsed.TotalSeconds, 0.001);
                progress?.Report(new TransferProgressDto(
                    i + 1,
                    batch.ItemCount,
                    item.DisplayTitle,
                    completedBytesBeforeItem,
                    totalBatchBytes,
                    speed));

                continue;
            }

            if (string.IsNullOrWhiteSpace(item.FullPath) || !File.Exists(item.FullPath))
                throw new FileNotFoundException($"File not found: {item.FileName}", item.FullPath);

            await using var fileStream = new FileStream(
                item.FullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                BufferSize,
                useAsync: true);

            long exactLength = fileStream.Length;

            // Request resume offset from receiver
            _resumeOffsetTcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            await SendControlFrameAsync(new PeerMessage
            {
                Kind = "ITEM_START",
                ItemId = item.Id,
                SizeBytes = exactLength
            }, cancellationToken);

            long resumeOffset = await _resumeOffsetTcs.Task.WaitAsync(cancellationToken);
            if (resumeOffset < 0 || resumeOffset >= exactLength)
                resumeOffset = 0;

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[BufferSize];

            // Hash already-received prefix if resuming
            if (resumeOffset > 0)
            {
                long remainingPrefix = resumeOffset;
                while (remainingPrefix > 0)
                {
                    int toRead = (int)Math.Min(buffer.Length, remainingPrefix);
                    int read = await fileStream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken);
                    if (read == 0)
                        break;
                    hasher.AppendData(buffer, 0, read);
                    remainingPrefix -= read;
                }
            }

            long sentForThisItem = resumeOffset;
            long bytesTransferredThisSession = 0;

            await _writeLock.WaitAsync(cancellationToken);
            try
            {
                int bytesRead;
                while ((bytesRead = await fileStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
                {
                    await WriteEncryptedBytesAsync(_stream!, _aesKey, buffer.AsMemory(0, bytesRead), cancellationToken);
                    hasher.AppendData(buffer, 0, bytesRead);
                    sentForThisItem += bytesRead;
                    bytesTransferredThisSession += bytesRead;

                    long nowMs = sw.ElapsedMilliseconds;
                    if (nowMs - lastReportMs >= ProgressThrottleMs || sentForThisItem == exactLength)
                    {
                        lastReportMs = nowMs;
                        long totalReported = completedBytesBeforeItem + sentForThisItem;
                        double speed = bytesTransferredThisSession / Math.Max(sw.Elapsed.TotalSeconds, 0.001);
                        progress?.Report(new TransferProgressDto(
                            i + 1,
                            batch.ItemCount,
                            item.FileName,
                            totalReported,
                            totalBatchBytes,
                            speed));
                    }
                }

                var sha256Hex = Convert.ToHexString(hasher.GetHashAndReset());

                // Send encrypted ITEM_END control frame
                var endBytes = JsonSerializer.SerializeToUtf8Bytes(new PeerMessage
                {
                    Kind = "ITEM_END",
                    ItemId = item.Id,
                    SizeBytes = exactLength,
                    Sha256Hex = sha256Hex
                }, JsonOptions);
                await WriteEncryptedBytesAsync(_stream!, _aesKey, endBytes, cancellationToken);
                await _stream!.FlushAsync(cancellationToken);

                completedBytesBeforeItem += exactLength;
            }
            finally
            {
                _writeLock.Release();
            }
        }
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
                var client = await _listener.AcceptTcpClientAsync(ct);
                client.NoDelay = true;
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
        try
        {
            while (!ct.IsCancellationRequested && _stream is not null)
            {
                var msg = await ReadMessageFrameAsync(_stream, _aesKey, ct);
                if (msg is null)
                {
                    _peerClosedTcs?.TrySetResult(true);
                    if (!_isClosingGracefully)
                        PeerDisconnected?.Invoke(this, "Sender disconnected.");
                    break;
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
                        await HandleIncomingBinaryItemAsync(msg.ItemId, msg.SizeBytes, ct);
                        break;

                    case "CANCELLED":
                        SessionCancelled?.Invoke(this, msg.Message ?? "Cancelled by sender.");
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
            if (!_isClosingGracefully)
                PeerDisconnected?.Invoke(this, ex.Message);
        }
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
                var chunk = await ReadEncryptedBytesAsync(_stream!, _aesKey, ct);
                if (chunk is null)
                    throw new EndOfStreamException("Connection closed during file transfer.");

                await appendStream.WriteAsync(chunk, ct);
                hasher.AppendData(chunk);
                receivedForItem += chunk.Length;
                bytesDownloadedThisSession += chunk.Length;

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
        await _writeLock.WaitAsync(ct);
        try
        {
            if (_stream is null)
                throw new InvalidOperationException("Not connected to peer.");

            await WriteFrameDirectAsync(_stream, _aesKey, message, ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task WriteFrameDirectAsync(NetworkStream stream, byte[]? aesKey, PeerMessage message, CancellationToken ct)
    {
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
        await WriteEncryptedBytesAsync(stream, aesKey, jsonBytes, ct);
        await stream.FlushAsync(ct);
    }

    private static async Task WriteEncryptedBytesAsync(NetworkStream stream, byte[]? aesKey, ReadOnlyMemory<byte> plaintext, CancellationToken ct)
    {
        if (aesKey is null)
        {
            var lenPrefix = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(lenPrefix, plaintext.Length);
            await stream.WriteAsync(lenPrefix, ct);
            await stream.WriteAsync(plaintext, ct);
            return;
        }

        byte[] nonce = new byte[NonceSize];
        RandomNumberGenerator.Fill(nonce);

        byte[] tag = new byte[TagSize];
        byte[] cipher = new byte[plaintext.Length];

        using var aes = new AesGcm(aesKey, TagSize);
        aes.Encrypt(nonce, plaintext.Span, cipher, tag);

        var frameLen = NonceSize + TagSize + cipher.Length;
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, frameLen);

        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(nonce, ct);
        await stream.WriteAsync(tag, ct);
        await stream.WriteAsync(cipher, ct);
    }

    private static async Task<PeerMessage?> ReadMessageFrameAsync(NetworkStream stream, byte[]? aesKey, CancellationToken ct)
    {
        var bytes = await ReadEncryptedBytesAsync(stream, aesKey, ct);
        if (bytes is null)
            return null;

        return JsonSerializer.Deserialize<PeerMessage>(bytes, JsonOptions);
    }

    private static async Task<byte[]?> ReadEncryptedBytesAsync(NetworkStream stream, byte[]? aesKey, CancellationToken ct)
    {
        var lengthPrefix = new byte[4];
        if (!await ReadExactAsync(stream, lengthPrefix, ct))
            return null;

        int length = BinaryPrimitives.ReadInt32BigEndian(lengthPrefix);
        if (length <= 0 || length > MaxFrameBytes)
            throw new InvalidDataException($"Invalid frame size ({length} bytes).");

        var payload = new byte[length];
        if (!await ReadExactAsync(stream, payload, ct))
            return null;

        if (aesKey is null)
            return payload;

        if (length < NonceSize + TagSize)
            throw new InvalidDataException("Encrypted frame is truncated.");

        var nonce = payload.AsSpan(0, NonceSize);
        var tag = payload.AsSpan(NonceSize, TagSize);
        var cipher = payload.AsSpan(NonceSize + TagSize);
        var plaintext = new byte[cipher.Length];

        using var aes = new AesGcm(aesKey, TagSize);
        aes.Decrypt(nonce, cipher, tag, plaintext);
        return plaintext;
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct);
            if (read == 0)
                return false;
            offset += read;
        }
        return true;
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
