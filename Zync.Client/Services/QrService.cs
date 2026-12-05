using System.Text.Json;
using QRCoder;
using Zync.Contracts.Models;

namespace Zync.Client.Services;

public class QrService : IQrService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public string SerializePayload(TransferSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (!session.IsQrValid)
            throw new InvalidOperationException("QR code is no longer valid for this session.");

        var payload = new QrSessionPayload
        {
            Version = QrSessionPayload.CurrentVersion,
            ServerUrl = session.ServerUrl,
            SessionId = session.SessionId,
            SessionToken = session.SessionToken
        };

        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    public byte[] GenerateQrPng(string payload, int pixelsPerModule = 10)
    {
        if (string.IsNullOrWhiteSpace(payload))
            throw new ArgumentException("QR payload cannot be empty.", nameof(payload));

        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
        using var pngCode = new PngByteQRCode(data);
        return pngCode.GetGraphic(pixelsPerModule);
    }

    public QrValidationResult ParseAndValidate(string? rawPayload)
    {
        if (string.IsNullOrWhiteSpace(rawPayload))
            return new QrValidationResult(false, null, "Scanned QR code is empty.");

        QrSessionPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<QrSessionPayload>(rawPayload.Trim(), JsonOptions);
        }
        catch (JsonException)
        {
            return new QrValidationResult(false, null, "Invalid QR code format. Please scan a Zync session QR code.");
        }

        if (payload is null)
            return new QrValidationResult(false, null, "Could not read QR session payload.");

        if (payload.Version != QrSessionPayload.CurrentVersion)
            return new QrValidationResult(false, null, $"Unsupported Zync QR version ({payload.Version}).");

        if (string.IsNullOrWhiteSpace(payload.SessionId) || string.IsNullOrWhiteSpace(payload.SessionToken))
            return new QrValidationResult(false, null, "QR code is missing required session credentials.");

        return new QrValidationResult(true, payload, null);
    }
}
