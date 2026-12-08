namespace Conduit.Core.Models;

public sealed class PersistedSegment
{
    public int Id { get; set; }
    public long StartOffset { get; set; }
    public long CurrentOffset { get; set; }
    public long EndOffset { get; set; }
}

public sealed class DownloadStateFile
{
    public int SchemaVersion { get; set; } = 1;
    public Guid Id { get; set; }
    public string Url { get; set; } = string.Empty;
    public string ResolvedUrl { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string DestinationDirectory { get; set; } = string.Empty;
    public string TempFilePath { get; set; } = string.Empty;
    public long? TotalBytes { get; set; }
    public bool SupportsRanges { get; set; }
    public string? ETag { get; set; }
    public DateTimeOffset? LastModified { get; set; }
    public int ConnectionCount { get; set; } = 8;
    public Dictionary<string, string>? CustomHeaders { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public List<PersistedSegment> Segments { get; set; } = [];
}

public sealed class DownloadCatalogEntry
{
    public Guid Id { get; set; }
    public DownloadKind Kind { get; set; } = DownloadKind.Http;
    public string Url { get; set; } = string.Empty;
    public string ResolvedUrl { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string DestinationDirectory { get; set; } = string.Empty;
    public string? FinalFilePath { get; set; }
    public string TempFilePath { get; set; } = string.Empty;
    public string StateFilePath { get; set; } = string.Empty;
    public string? TorrentFilePath { get; set; }
    public string? InfoHash { get; set; }
    public int FileCount { get; set; } = 1;
    public DownloadState State { get; set; }
    public long BytesDownloaded { get; set; }
    public long? TotalBytes { get; set; }
    public bool SupportsRanges { get; set; }
    public int ConnectionCount { get; set; } = 8;
    public string? ETag { get; set; }
    public DateTimeOffset? LastModified { get; set; }
    public string? ErrorMessage { get; set; }
    public bool RequiresRestart { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public Dictionary<string, string>? CustomHeaders { get; set; }
}

public sealed class DownloadCatalogFile
{
    public int SchemaVersion { get; set; } = 1;
    public List<DownloadCatalogEntry> Downloads { get; set; } = [];
}
