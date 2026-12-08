using System.Net;
using System.Net.Sockets;
using Conduit.Core.Models;
using Conduit.Core.Persistence;
using MonoTorrent;
using MonoTorrent.Client;

namespace Conduit.Core.Engine;

internal sealed class TorrentEngineHost : IAsyncDisposable
{
    private readonly string _dataDirectory;
    private readonly DownloadEngineOptions _options;
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private ClientEngine? _engine;
    private ConduitSettings _currentSettings = new();
    private bool _disposed;

    public TorrentEngineHost(string? dataDirectory, DownloadEngineOptions options)
    {
        _dataDirectory = dataDirectory ?? SettingsStore.GetDefaultDataDirectory();
        _options = options;
    }

    public string TorrentsStorageDirectory => Path.Combine(_dataDirectory, "torrents");

    public bool IsInitialized => _engine is not null;

    public async Task<ClientEngine> EnsureEngineAsync(CancellationToken ct = default)
    {
        if (_engine is not null)
        {
            return _engine;
        }

        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_engine is not null)
            {
                return _engine;
            }

            ObjectDisposedException.ThrowIf(_disposed, this);

            var cacheDir = Path.Combine(_dataDirectory, "torrent-cache");
            Directory.CreateDirectory(cacheDir);
            Directory.CreateDirectory(TorrentsStorageDirectory);

            var settings = BuildEngineSettings(_currentSettings, cacheDir);
            _engine = new ClientEngine(settings);
            return _engine;
        }
        finally
        {
            _initGate.Release();
        }
    }

    public async Task UpdateSettingsAsync(ConduitSettings settings, CancellationToken ct = default)
    {
        _currentSettings = settings.Clone();

        if (_engine is null)
        {
            return;
        }

        await _initGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_engine is null || _disposed)
            {
                return;
            }

            var cacheDir = Path.Combine(_dataDirectory, "torrent-cache");
            var updated = BuildEngineSettings(_currentSettings, cacheDir);
            await _engine.UpdateSettingsAsync(updated).ConfigureAwait(false);
        }
        finally
        {
            _initGate.Release();
        }
    }

    public TorrentSettings CreateTorrentSettings()
    {
        var enableDht = _options.EnableTorrentDht && _currentSettings.EnableDht;
        return new TorrentSettingsBuilder
        {
            AllowDht = enableDht,
            AllowPeerExchange = true,
            CreateContainingDirectory = true,
            MaximumConnections = 150
        }.ToSettings();
    }

    public bool SeedCompletedTorrents => _currentSettings.SeedCompletedTorrents;

    public async Task<bool> TryAddDirectPeerAsync(string infoHashHex, Uri peerUri, CancellationToken ct = default)
    {
        if (_engine is null)
        {
            return false;
        }

        foreach (var manager in _engine.Torrents)
        {
            var hex = manager.InfoHashes.V1OrV2.ToHex();
            if (string.Equals(hex, infoHashHex, StringComparison.OrdinalIgnoreCase))
            {
                await manager.AddPeerAsync(new PeerInfo(peerUri)).ConfigureAwait(false);
                return true;
            }
        }

        return false;
    }

    private EngineSettings BuildEngineSettings(ConduitSettings settings, string cacheDir)
    {
        var bindAddress = _options.TorrentBindAddress ?? IPAddress.Any;
        var listenPort = Math.Clamp(settings.TorrentListenPort, 0, 65535);
        var enableDht = _options.EnableTorrentDht && settings.EnableDht;

        var downloadRateLimit = settings.IsSpeedLimitEnabled
            ? (int)Math.Clamp(settings.SpeedLimitBytesPerSecond, 64 * 1024, int.MaxValue)
            : 0;

        var uploadRateLimit = settings.MaxUploadSpeedBytesPerSecond > 0
            ? (int)Math.Clamp(settings.MaxUploadSpeedBytesPerSecond, 16 * 1024, int.MaxValue)
            : 0;

        var listenEndPoints = new Dictionary<string, IPEndPoint>
        {
            ["ipv4"] = new IPEndPoint(bindAddress, listenPort)
        };

        if (_options.TorrentBindAddress is null && Socket.OSSupportsIPv6)
        {
            listenEndPoints["ipv6"] = new IPEndPoint(IPAddress.IPv6Any, listenPort);
        }

        return new EngineSettingsBuilder
        {
            CacheDirectory = cacheDir,
            AutoSaveLoadFastResume = true,
            AutoSaveLoadDhtCache = enableDht,
            AutoSaveLoadMagnetLinkMetadata = true,
            AllowPortForwarding = _options.EnableTorrentPortForwarding,
            AllowLocalPeerDiscovery = _options.EnableTorrentLocalPeerDiscovery,
            UsePartialFiles = _options.UsePartialTorrentFiles,
            ListenEndPoints = listenEndPoints,
            DhtEndPoint = enableDht ? new IPEndPoint(bindAddress, listenPort) : null,
            MaximumDownloadRate = downloadRateLimit,
            MaximumUploadRate = uploadRateLimit,
            MaximumConnections = 400,
            MaximumHalfOpenConnections = 64,
            ConnectionTimeout = TimeSpan.FromSeconds(5),
            DiskCacheBytes = 64 * 1024 * 1024,
            MaximumOpenFiles = 128
        }.ToSettings();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        ClientEngine? engine;
        await _initGate.WaitAsync().ConfigureAwait(false);
        try
        {
            engine = _engine;
            _engine = null;
        }
        finally
        {
            _initGate.Release();
        }

        if (engine is not null)
        {
            try
            {
                await engine.StopAllAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            }
            catch
            {
            }

            engine.Dispose();
        }

        _initGate.Dispose();
    }
}
