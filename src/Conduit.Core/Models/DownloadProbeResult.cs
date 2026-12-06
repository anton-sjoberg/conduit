namespace Conduit.Core.Models;

public sealed record DownloadProbeResult(
    string RequestedUrl,
    string ResolvedUrl,
    string FileName,
    long? TotalBytes,
    bool SupportsRanges,
    string? ETag,
    DateTimeOffset? LastModified,
    string? ContentType);
