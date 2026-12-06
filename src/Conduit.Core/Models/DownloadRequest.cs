namespace Conduit.Core.Models;

public sealed class DownloadRequest
{
    public string Url { get; init; } = string.Empty;
    public string? DestinationDirectory { get; init; }
    public string? FileNameOverride { get; init; }
    public int? ConnectionCount { get; init; }
    public IReadOnlyDictionary<string, string>? CustomHeaders { get; init; }
    public DownloadProbeResult? PrefetchedProbe { get; init; }
    public bool StartImmediately { get; init; } = true;
}
