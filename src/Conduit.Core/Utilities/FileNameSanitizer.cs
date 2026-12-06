using System.Net.Http.Headers;
using System.Text;

namespace Conduit.Core.Utilities;

public static class FileNameSanitizer
{
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly HashSet<char> InvalidChars =
    [
        .. Path.GetInvalidFileNameChars(),
        '<', '>', ':', '"', '/', '\\', '|', '?', '*'
    ];

    public static string ResolveFileName(
        ContentDispositionHeaderValue? contentDisposition,
        Uri? resolvedUri,
        string? explicitOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitOverride))
        {
            return Sanitize(explicitOverride);
        }

        var candidate = ExtractFromContentDisposition(contentDisposition);
        if (string.IsNullOrWhiteSpace(candidate) && resolvedUri is not null)
        {
            candidate = ExtractFromUri(resolvedUri);
        }

        return Sanitize(candidate);
    }

    public static string? ExtractFromContentDisposition(ContentDispositionHeaderValue? header)
    {
        if (header is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(header.FileNameStar))
        {
            return Unquote(header.FileNameStar);
        }

        if (!string.IsNullOrWhiteSpace(header.FileName))
        {
            return Unquote(header.FileName);
        }

        return null;
    }

    public static string? ExtractFromUri(Uri uri)
    {
        var path = uri.AbsolutePath;
        if (string.IsNullOrWhiteSpace(path) || path == "/")
        {
            return null;
        }

        var trimmed = path.TrimEnd('/');
        var lastSlash = trimmed.LastIndexOf('/');
        var rawSegment = lastSlash >= 0 ? trimmed[(lastSlash + 1)..] : trimmed;
        if (string.IsNullOrWhiteSpace(rawSegment))
        {
            return null;
        }

        try
        {
            return Uri.UnescapeDataString(rawSegment);
        }
        catch (UriFormatException)
        {
            return rawSegment;
        }
    }

    public static string Sanitize(string? rawName, string fallback = "download.bin")
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return fallback;
        }

        var normalized = rawName.Replace('\\', '/');
        var lastSlash = normalized.LastIndexOf('/');
        if (lastSlash >= 0)
        {
            normalized = normalized[(lastSlash + 1)..];
        }

        normalized = normalized.Trim();

        var sb = new StringBuilder(normalized.Length);
        foreach (var ch in normalized)
        {
            if (ch < 32 || InvalidChars.Contains(ch))
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }

        var cleaned = sb.ToString().Trim().TrimEnd('.', ' ');

        while (cleaned.Contains("..", StringComparison.Ordinal))
        {
            cleaned = cleaned.Replace("..", "_", StringComparison.Ordinal);
        }

        cleaned = cleaned.Trim('.', ' ');

        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return fallback;
        }

        var nameWithoutExt = Path.GetFileNameWithoutExtension(cleaned);
        var ext = Path.GetExtension(cleaned);
        if (ReservedDeviceNames.Contains(nameWithoutExt))
        {
            cleaned = $"_{nameWithoutExt}{ext}";
        }

        const int maxLength = 200;
        if (cleaned.Length > maxLength)
        {
            var safeExt = ext.Length <= 32 ? ext : string.Empty;
            var baseLen = Math.Max(1, maxLength - safeExt.Length);
            cleaned = cleaned[..baseLen].TrimEnd('.', ' ') + safeExt;
        }

        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    public static string GetUniqueFilePath(string directory, string fileName, bool reserveConduitTemp = false)
    {
        var safeName = Sanitize(fileName);
        var baseName = Path.GetFileNameWithoutExtension(safeName);
        var ext = Path.GetExtension(safeName);

        var candidate = Path.Combine(directory, safeName);
        if (!IsOccupied(candidate, reserveConduitTemp))
        {
            return candidate;
        }

        for (var i = 1; i < 10_000; i++)
        {
            var numbered = $"{baseName} ({i}){ext}";
            candidate = Path.Combine(directory, numbered);
            if (!IsOccupied(candidate, reserveConduitTemp))
            {
                return candidate;
            }
        }

        return Path.Combine(directory, $"{baseName} ({Guid.NewGuid():N}){ext}");
    }

    private static bool IsOccupied(string targetPath, bool checkConduitTemp)
    {
        if (File.Exists(targetPath) || Directory.Exists(targetPath))
        {
            return true;
        }

        if (checkConduitTemp && (File.Exists(targetPath + ".conduit") || File.Exists(targetPath + ".conduit.state")))
        {
            return true;
        }

        return false;
    }

    private static string Unquote(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            return trimmed[1..^1];
        }

        return trimmed;
    }
}
