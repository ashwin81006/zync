using Zync.Contracts.Models;

namespace Zync.Client.Services;

public record QrValidationResult(bool IsValid, QrSessionPayload? Payload, string? ErrorMessage);

public interface IQrService
{
    string SerializePayload(TransferSession session);
    byte[] GenerateQrPng(string payload, int pixelsPerModule = 10);
    QrValidationResult ParseAndValidate(string? rawPayload);
}
