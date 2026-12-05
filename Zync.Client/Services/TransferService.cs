using System.Net;
using System.Security.Cryptography;
using System.Text;
using Zync.Contracts.Enums;
using Zync.Contracts.Models;

namespace Zync.Client.Services;

public class TransferService : ITransferService
{
    private const int BufferSize = 65536;

    private readonly IConnectionService _connectionService;
    private readonly IStorageService _storageService;
    private readonly HttpClient _httpClient;

    public TransferService(IConnectionService connectionService, IStorageService storageService)
    {
        _connectionService = connectionService;
        _storageService = storageService;
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(30)
        };
    }

    public async Task SendBatchAsync(
        string serverUrl,
        string sessionId,
        string transferSecret,
        TransferBatch batch,
        IProgress<TransferProgressDto>? progress = null,
        CancellationToken cancellationToken = default)
    {
        long totalBatchBytes = Math.Max(batch.TotalSizeBytes, 1);
        long completedBytesBeforeItem = 0;

        for (int i = 0; i < batch.Items.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = batch.Items[i];

            if (item.Type is TransferItemType.Link or TransferItemType.Text)
            {
                var utf8Bytes = Encoding.UTF8.GetBytes(item.TextContent);
                var hashHex = Convert.ToHexString(SHA256.HashData(utf8Bytes));

                completedBytesBeforeItem += item.SizeBytes;
                progress?.Report(new TransferProgressDto(
                    i + 1,
                    batch.ItemCount,
                    item.DisplayTitle,
                    completedBytesBeforeItem,
                    totalBatchBytes));

                await _connectionService.NotifyItemUploadedAsync(new UploadedItemDto(item.Id, hashHex, item.SizeBytes));
                continue;
            }

            if (string.IsNullOrWhiteSpace(item.FullPath) || !File.Exists(item.FullPath))
                throw new FileNotFoundException($"File not found: {item.FileName}", item.FullPath);

            var uploadUrl = $"{serverUrl.TrimEnd('/')}/api/transfer/{Uri.EscapeDataString(sessionId)}/items/{item.Id:D}";

            await using var fileStream = new FileStream(
                item.FullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                BufferSize,
                useAsync: true);

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long baseBytes = completedBytesBeforeItem;

            var content = new StreamingHashingContent(
                fileStream,
                item.SizeBytes,
                hasher,
                bytesReadForThisFile =>
                {
                    progress?.Report(new TransferProgressDto(
                        i + 1,
                        batch.ItemCount,
                        item.FileName,
                        baseBytes + bytesReadForThisFile,
                        totalBatchBytes));
                },
                cancellationToken);

            using var request = new HttpRequestMessage(HttpMethod.Put, uploadUrl)
            {
                Content = content
            };
            request.Headers.Add("X-Zync-Transfer-Secret", transferSecret);

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();

            var sha256Hex = Convert.ToHexString(hasher.GetHashAndReset());
            completedBytesBeforeItem += item.SizeBytes;

            await _connectionService.NotifyItemUploadedAsync(new UploadedItemDto(item.Id, sha256Hex, item.SizeBytes));
        }
    }

    public async Task<ReceivedItemResult> ReceiveItemAsync(
        string serverUrl,
        string sessionId,
        string transferSecret,
        TransferItemMetadataDto metadata,
        UploadedItemDto uploaded,
        IProgress<long>? bytesProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (metadata.Type is TransferItemType.Link or TransferItemType.Text)
        {
            var utf8Bytes = Encoding.UTF8.GetBytes(metadata.TextContent);
            var actualHash = Convert.ToHexString(SHA256.HashData(utf8Bytes));

            if (!string.Equals(actualHash, uploaded.Sha256Hex, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Integrity check failed for '{metadata.DisplayTitle}'.");

            return new ReceivedItemResult(
                metadata.Id,
                metadata.Type,
                metadata.DisplayTitle,
                metadata.DisplaySubtitle,
                metadata.BadgeLabel,
                SavedFilePath: null,
                TextContent: metadata.TextContent);
        }

        var downloadUrl = $"{serverUrl.TrimEnd('/')}/api/transfer/{Uri.EscapeDataString(sessionId)}/items/{metadata.Id:D}";
        var tempPath = _storageService.CreateTempFilePath();

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
            request.Headers.Add("X-Zync-Transfer-Secret", transferSecret);

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            await using var networkStream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            await using (var tempFileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true))
            {
                var buffer = new byte[BufferSize];
                long totalRead = 0;
                int bytesRead;

                while ((bytesRead = await networkStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
                {
                    await tempFileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
                    hasher.AppendData(buffer, 0, bytesRead);
                    totalRead += bytesRead;
                    bytesProgress?.Report(totalRead);
                }
            }

            var actualHash = Convert.ToHexString(hasher.GetHashAndReset());
            if (!string.Equals(actualHash, uploaded.Sha256Hex, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"SHA-256 verification failed for '{metadata.FileName}'.");

            var savedPath = _storageService.MoveTempToReceivedFolder(tempPath, metadata.FileName, metadata.Type);

            return new ReceivedItemResult(
                metadata.Id,
                metadata.Type,
                metadata.DisplayTitle,
                $"Saved · {TransferItem.FormatBytes(uploaded.SizeBytes)}",
                metadata.BadgeLabel,
                SavedFilePath: savedPath,
                TextContent: null);
        }
        catch
        {
            _storageService.DeleteIfExists(tempPath);
            throw;
        }
    }

    private sealed class StreamingHashingContent : HttpContent
    {
        private readonly Stream _source;
        private readonly long _length;
        private readonly IncrementalHash _hasher;
        private readonly Action<long> _onBytesRead;
        private readonly CancellationToken _ct;

        public StreamingHashingContent(
            Stream source,
            long length,
            IncrementalHash hasher,
            Action<long> onBytesRead,
            CancellationToken ct)
        {
            _source = source;
            _length = length;
            _hasher = hasher;
            _onBytesRead = onBytesRead;
            _ct = ct;
            Headers.ContentLength = length;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var buffer = new byte[BufferSize];
            long totalRead = 0;
            int read;

            while ((read = await _source.ReadAsync(buffer.AsMemory(0, buffer.Length), _ct)) > 0)
            {
                await stream.WriteAsync(buffer.AsMemory(0, read), _ct);
                _hasher.AppendData(buffer, 0, read);
                totalRead += read;
                _onBytesRead(totalRead);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _length;
            return true;
        }
    }
}
