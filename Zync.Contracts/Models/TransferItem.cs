using System.Text;
using Zync.Contracts.Enums;

namespace Zync.Contracts.Models;

public class TransferItem
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public TransferItemType Type { get; init; }

    // Binary content metadata (File / Image)
    public string FileName { get; init; } = string.Empty;
    public string Extension { get; init; } = string.Empty;
    public string FullPath { get; init; } = string.Empty;

    // Structured content payload (Link / Text)
    public string TextContent { get; init; } = string.Empty;

    public long SizeBytes { get; init; }
    public string FormattedSize => FormatBytes(SizeBytes);
    public bool HasThumbnail => Type == TransferItemType.Image &&
        !string.IsNullOrWhiteSpace(FullPath) &&
        !FullPath.StartsWith("content://", StringComparison.OrdinalIgnoreCase);
    public bool ShowBadge => !HasThumbnail;

    public string BadgeLabel => Type switch
    {
        TransferItemType.Link => "LINK",
        TransferItemType.Text => "TEXT",
        TransferItemType.Image => string.IsNullOrWhiteSpace(Extension) ? "IMG" : Extension.TrimStart('.').ToUpperInvariant(),
        _ => string.IsNullOrWhiteSpace(Extension) ? "FILE" : Extension.TrimStart('.').ToUpperInvariant()
    };

    public string DisplayTitle => Type switch
    {
        TransferItemType.Link => Uri.TryCreate(TextContent, UriKind.Absolute, out var uri) ? uri.Host : TextContent,
        TransferItemType.Text => GetSingleLinePreview(TextContent, 60),
        _ => FileName
    };

    public string DisplaySubtitle => Type switch
    {
        TransferItemType.Link => TextContent,
        TransferItemType.Text => $"{TextContent.Length} chars · {FormattedSize}",
        TransferItemType.Image => $"Image · {FormattedSize}",
        _ => FormattedSize
    };

    public static TransferItem FromFile(string fileName, string extension, string fullPath, long sizeBytes, bool isImage = false) => new()
    {
        Type = isImage ? TransferItemType.Image : TransferItemType.File,
        FileName = fileName,
        Extension = extension,
        FullPath = fullPath,
        SizeBytes = sizeBytes
    };

    public static TransferItem FromLink(string url)
    {
        var trimmed = url.Trim();
        return new TransferItem
        {
            Type = TransferItemType.Link,
            TextContent = trimmed,
            SizeBytes = Encoding.UTF8.GetByteCount(trimmed)
        };
    }

    public static TransferItem FromText(string text)
    {
        var trimmed = text.Trim();
        return new TransferItem
        {
            Type = TransferItemType.Text,
            TextContent = trimmed,
            SizeBytes = Encoding.UTF8.GetByteCount(trimmed)
        };
    }

    public static TransferItem FromLinkOrText(string input)
    {
        var trimmed = input.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return FromLink(trimmed);
        }

        return FromText(trimmed);
    }

    private static string GetSingleLinePreview(string text, int maxLength)
    {
        var singleLine = text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
        return singleLine.Length <= maxLength
            ? singleLine
            : $"{singleLine[..maxLength]}…";
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = bytes;
        int unitIndex = 0;

        while (size >= 1024 && unitIndex < units.Length - 1)
        {
            size /= 1024;
            unitIndex++;
        }

        return unitIndex == 0
            ? $"{size:0} {units[unitIndex]}"
            : $"{size:0.##} {units[unitIndex]}";
    }
}
