using System.Net;

namespace Conduit.Core.Engine;

public sealed class DownloadEngineOptions
{
    public long MultiSegmentThresholdBytes { get; init; } = 1L * 1024 * 1024;
    public long MinStealRemainingBytes { get; init; } = 512L * 1024;
    public int BufferSizeBytes { get; init; } = 128 * 1024;
    public int MaxRetriesPerSegment { get; init; } = 5;
    public TimeSpan BaseRetryDelay { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan CheckpointInterval { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromSeconds(20);

    // BitTorrent engine options (overridable for isolated loopback tests)
    public bool EnableTorrentPortForwarding { get; init; } = true;
    public bool EnableTorrentLocalPeerDiscovery { get; init; } = true;
    public bool EnableTorrentDht { get; init; } = true;
    public IPAddress? TorrentBindAddress { get; init; }
    public bool UsePartialTorrentFiles { get; init; } = true;
}
