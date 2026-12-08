namespace Conduit.App.Services;

public static class FormatHelper
{
    private static readonly string[] SizeUnits = ["B", "KB", "MB", "GB", "TB"];

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0)
        {
            return "0 B";
        }

        double value = bytes;
        var unit = 0;
        while (value >= 1024.0 && unit < SizeUnits.Length - 1)
        {
            value /= 1024.0;
            unit++;
        }

        return unit == 0 ? $"{bytes} B" : $"{value:F1} {SizeUnits[unit]}";
    }

    public static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0.5)
        {
            return string.Empty;
        }

        double value = bytesPerSecond;
        var unit = 0;
        while (value >= 1024.0 && unit < SizeUnits.Length - 1)
        {
            value /= 1024.0;
            unit++;
        }

        return unit == 0 ? $"{value:F0} B/s" : $"{value:F1} {SizeUnits[unit]}/s";
    }

    public static string FormatEta(TimeSpan? eta)
    {
        if (!eta.HasValue || eta.Value <= TimeSpan.Zero)
        {
            return string.Empty;
        }

        var ts = eta.Value;
        if (ts.TotalDays > 99)
        {
            return string.Empty;
        }

        if (ts.TotalHours >= 1)
        {
            return $"{(int)ts.TotalHours}h {ts.Minutes:D2}m left";
        }

        if (ts.TotalMinutes >= 1)
        {
            return $"{ts.Minutes}m {ts.Seconds:D2}s left";
        }

        return $"{Math.Max(1, (int)Math.Ceiling(ts.TotalSeconds))}s left";
    }

    public static string GetHostDisplay(string url)
    {
        if (IsMagnetUri(url))
        {
            return "BitTorrent · Magnet";
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
        {
            return uri.Host;
        }

        return url;
    }

    public static bool IsMagnetUri(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var trimmed = candidate.Trim();
        return trimmed.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase)
               && trimmed.Contains("xt=urn:", StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryNormalizeHttpUrl(string? candidate, out string normalizedUrl)
    {
        normalizedUrl = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var trimmed = candidate.Trim();
        if (trimmed.Contains('\n') || trimmed.Contains('\r') || trimmed.Length > 4096)
        {
            return false;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
            !string.IsNullOrWhiteSpace(uri.Host))
        {
            normalizedUrl = uri.ToString();
            return true;
        }

        return false;
    }

    public static bool TryNormalizeDownloadTarget(string? candidate, out string normalized, out bool isMagnet)
    {
        isMagnet = false;
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        var trimmed = candidate.Trim();
        if (trimmed.Contains('\n') || trimmed.Contains('\r') || trimmed.Length > 8192)
        {
            return false;
        }

        if (IsMagnetUri(trimmed))
        {
            normalized = trimmed;
            isMagnet = true;
            return true;
        }

        return TryNormalizeHttpUrl(trimmed, out normalized);
    }

    public static string GetFileIconGlyph(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".zip" or ".7z" or ".rar" or ".tar" or ".gz" or ".xz" or ".bz2" => "\uE8B7",
            ".exe" or ".msi" or ".msix" or ".msixbundle" or ".appx" => "\uE756",
            ".iso" or ".img" or ".vhd" or ".vhdx" => "\uE958",
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" or ".wmv" => "\uE714",
            ".mp3" or ".flac" or ".wav" or ".aac" or ".ogg" or ".m4a" => "\uE8D6",
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".svg" or ".bmp" => "\uEB9F",
            ".pdf" or ".doc" or ".docx" or ".txt" or ".md" or ".epub" => "\uE8A5",
            ".torrent" => "\uE774",
            _ => "\uE8A5"
        };
    }
}
