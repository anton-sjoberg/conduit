namespace Conduit.Core.Models;

public sealed class DownloadRequest
{
    public string Url { get; init; } = string.Empty;
    public string? TorrentFilePath { get; init; }
    public byte[]? TorrentBytes { get; init; }
    public string? DestinationDirectory { get; init; }
    public string? FileNameOverride { get; init; }
    public int? ConnectionCount { get; init; }
    public IReadOnlyDictionary<string, string>? CustomHeaders { get; init; }
    public DownloadProbeResult? PrefetchedProbe { get; init; }
    public TorrentProbeResult? PrefetchedTorrentProbe { get; init; }
    public bool StartImmediately { get; init; } = true;

    public bool IsTorrentRequest =>
        !string.IsNullOrWhiteSpace(TorrentFilePath)
        || TorrentBytes is { Length: > 0 }
        || IsMagnetUri(Url)
        || IsLocalTorrentPath(Url);

    public static bool IsMagnetUri(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.TrimStart().StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase);

    public static bool IsLocalTorrentPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim().Trim('"');
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return trimmed.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase) && File.Exists(trimmed);
    }
}
