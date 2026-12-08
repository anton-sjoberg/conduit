namespace Conduit.Core.Models;

public sealed record TorrentFilePreview(string Path, long Length);

public sealed record TorrentProbeResult(
    string Name,
    string InfoHash,
    long? TotalBytes,
    int FileCount,
    int TrackerCount,
    bool IsMagnetOnly,
    string Source,
    IReadOnlyList<TorrentFilePreview> Files);
