using Conduit.Core.Models;
using Conduit.Core.Utilities;
using MonoTorrent;
using MonoTorrent.Client;

namespace Conduit.Core.Engine;

internal sealed class TorrentDownloadJob : IDownloadJob
{
    private const int MaxVisualSegments = 96;

    private readonly TorrentEngineHost _engineHost;
    private readonly Lock _stateLock = new();

    private CancellationTokenSource? _runCts;
    private Task? _activeRunTask;
    private TorrentManager? _torrentManager;

    private DownloadState _state;
    private bool _stopForPause;
    private bool _stopForCancel;

    private string _sourceUrl;
    private string? _cachedTorrentFilePath;
    private string _fileName;
    private string _destinationDirectory;
    private string? _finalFilePath;
    private string? _infoHash;
    private long _bytesDownloaded;
    private long? _totalBytes;
    private int _fileCount;
    private string? _errorMessage;
    private DateTimeOffset? _completedAt;

    public Guid Id { get; }
    public DownloadKind Kind => DownloadKind.Torrent;
    public DateTimeOffset CreatedAt { get; }

    public TorrentDownloadJob(
        Guid id,
        string sourceUrl,
        string? cachedTorrentFilePath,
        string destinationDirectory,
        string displayName,
        string? infoHash,
        long? totalBytes,
        int fileCount,
        TorrentEngineHost engineHost)
    {
        Id = id;
        _sourceUrl = sourceUrl;
        _cachedTorrentFilePath = cachedTorrentFilePath;
        _destinationDirectory = destinationDirectory;
        _fileName = FileNameSanitizer.Sanitize(displayName, "torrent");
        _infoHash = infoHash;
        _totalBytes = totalBytes;
        _fileCount = Math.Max(1, fileCount);
        _engineHost = engineHost;
        CreatedAt = DateTimeOffset.UtcNow;
        _state = DownloadState.Queued;
    }

    public TorrentDownloadJob(DownloadCatalogEntry entry, TorrentEngineHost engineHost)
    {
        Id = entry.Id;
        _sourceUrl = entry.Url;
        _cachedTorrentFilePath = entry.TorrentFilePath;
        _destinationDirectory = entry.DestinationDirectory;
        _fileName = string.IsNullOrWhiteSpace(entry.FileName) ? "torrent" : entry.FileName;
        _finalFilePath = entry.FinalFilePath;
        _infoHash = entry.InfoHash;
        _bytesDownloaded = entry.BytesDownloaded;
        _totalBytes = entry.TotalBytes;
        _fileCount = Math.Max(1, entry.FileCount);
        _errorMessage = entry.ErrorMessage;
        CreatedAt = entry.CreatedAt == default ? DateTimeOffset.UtcNow : entry.CreatedAt;
        _completedAt = entry.CompletedAt;
        _engineHost = engineHost;

        _state = entry.State switch
        {
            DownloadState.Downloading or DownloadState.Probing => DownloadState.Paused,
            _ => entry.State
        };
    }

    public DownloadState State
    {
        get
        {
            lock (_stateLock)
            {
                return _state;
            }
        }
    }

    public DownloadSnapshot GetSnapshot()
    {
        TorrentManager? tm;
        lock (_stateLock)
        {
            tm = _torrentManager;
        }

        long downloaded;
        long? total;
        double progressRatio;
        double downloadSpeed = 0;
        double uploadSpeed = 0;
        int connectedPeers = 0;
        int connectedSeeds = 0;
        int activeConnections = 0;
        SegmentSnapshot[] segments = [];
        DownloadState currentState;

        lock (_stateLock)
        {
            currentState = _state;
            downloaded = _bytesDownloaded;
            total = _totalBytes;
        }

        if (tm is not null)
        {
            if (tm.HasMetadata && tm.Torrent is not null)
            {
                var torrentSize = tm.Torrent.Size;
                total = torrentSize;
                var computedBytes = tm.Complete
                    ? torrentSize
                    : (long)Math.Clamp(Math.Round(torrentSize * (tm.Progress / 100.0)), 0, torrentSize);
                downloaded = computedBytes;

                lock (_stateLock)
                {
                    _totalBytes = torrentSize;
                    _bytesDownloaded = computedBytes;
                    _fileName = tm.Torrent.Name;
                    _fileCount = Math.Max(1, tm.Files.Count);
                    _infoHash ??= tm.InfoHashes.V1OrV2.ToHex();
                }

                segments = BuildPieceMapSegments(tm, torrentSize);
            }

            if (currentState is DownloadState.Downloading or DownloadState.Probing)
            {
                downloadSpeed = tm.Monitor.DownloadRate;
                uploadSpeed = tm.Monitor.UploadRate;
                activeConnections = tm.OpenConnections;
                connectedPeers = tm.OpenConnections;
                connectedSeeds = tm.Peers.Seeds;
            }
        }

        progressRatio = currentState == DownloadState.Completed
            ? 1.0
            : (total is > 0 ? Math.Clamp((double)downloaded / total.Value, 0.0, 1.0) : 0.0);

        TimeSpan? eta = null;
        if (currentState == DownloadState.Downloading && total is > 0 && downloadSpeed > 1.0)
        {
            var remaining = Math.Max(0, total.Value - downloaded);
            var etaSeconds = remaining / downloadSpeed;
            if (etaSeconds < TimeSpan.MaxValue.TotalSeconds - 1)
            {
                eta = TimeSpan.FromSeconds(etaSeconds);
            }
        }

        lock (_stateLock)
        {
            return new DownloadSnapshot(
                Id: Id,
                Url: _sourceUrl,
                ResolvedUrl: _sourceUrl,
                FileName: _fileName,
                DestinationDirectory: _destinationDirectory,
                FinalFilePath: _finalFilePath,
                TempFilePath: string.Empty,
                State: _state,
                BytesDownloaded: downloaded,
                TotalBytes: total,
                ProgressRatio: progressRatio,
                SpeedBytesPerSecond: downloadSpeed,
                EstimatedTimeRemaining: eta,
                SupportsRanges: true,
                ConnectionCount: Math.Max(1, activeConnections),
                ActiveConnections: activeConnections,
                ETag: null,
                LastModified: null,
                ErrorMessage: _errorMessage,
                RequiresRestart: false,
                CreatedAt: CreatedAt,
                CompletedAt: _completedAt,
                Segments: segments,
                CustomHeaders: null,
                Kind: DownloadKind.Torrent,
                ConnectedPeers: connectedPeers,
                ConnectedSeeds: connectedSeeds,
                UploadSpeedBytesPerSecond: uploadSpeed,
                InfoHash: _infoHash,
                FileCount: _fileCount,
                TorrentFilePath: _cachedTorrentFilePath);
        }
    }

    public DownloadCatalogEntry ToCatalogEntry()
    {
        var snap = GetSnapshot();
        return new DownloadCatalogEntry
        {
            Id = Id,
            Kind = DownloadKind.Torrent,
            Url = snap.Url,
            ResolvedUrl = snap.ResolvedUrl,
            FileName = snap.FileName,
            DestinationDirectory = snap.DestinationDirectory,
            FinalFilePath = snap.FinalFilePath,
            TempFilePath = string.Empty,
            StateFilePath = string.Empty,
            TorrentFilePath = _cachedTorrentFilePath,
            InfoHash = snap.InfoHash,
            FileCount = snap.FileCount,
            State = snap.State,
            BytesDownloaded = snap.BytesDownloaded,
            TotalBytes = snap.TotalBytes,
            SupportsRanges = true,
            ConnectionCount = snap.ConnectionCount,
            ErrorMessage = snap.ErrorMessage,
            RequiresRestart = false,
            CreatedAt = CreatedAt,
            CompletedAt = snap.CompletedAt
        };
    }

    public bool TryMarkQueued()
    {
        lock (_stateLock)
        {
            if (_state is DownloadState.Completed or DownloadState.Downloading or DownloadState.Probing)
            {
                return false;
            }

            _errorMessage = null;
            _state = DownloadState.Queued;
            return true;
        }
    }

    public async Task PauseAsync()
    {
        Task? runTask;
        lock (_stateLock)
        {
            if (_state is DownloadState.Completed or DownloadState.Canceled or DownloadState.Paused)
            {
                return;
            }

            if (_state == DownloadState.Queued)
            {
                _state = DownloadState.Paused;
                return;
            }

            _stopForPause = true;
            _runCts?.Cancel();
            runTask = _activeRunTask;
        }

        if (runTask is not null)
        {
            try
            {
                await runTask.ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    public async Task CancelAsync(bool deletePartialFiles)
    {
        Task? runTask;
        lock (_stateLock)
        {
            if (_state == DownloadState.Completed)
            {
                return;
            }

            _stopForCancel = true;
            _runCts?.Cancel();
            runTask = _activeRunTask;

            if (runTask is null)
            {
                _state = DownloadState.Canceled;
            }
        }

        if (runTask is not null)
        {
            try
            {
                await runTask.ConfigureAwait(false);
            }
            catch
            {
            }
        }

        await DetachManagerAsync(deleteDownloadedData: deletePartialFiles).ConfigureAwait(false);

        if (deletePartialFiles)
        {
            lock (_stateLock)
            {
                _bytesDownloaded = 0;
            }
        }
    }

    public async Task ResetForRestartAsync()
    {
        await PauseAsync().ConfigureAwait(false);
        await DetachManagerAsync(deleteDownloadedData: true).ConfigureAwait(false);

        lock (_stateLock)
        {
            _bytesDownloaded = 0;
            _finalFilePath = null;
            _completedAt = null;
            _errorMessage = null;
            _state = DownloadState.Queued;
        }
    }

    public async Task RemoveCleanupAsync(bool deleteDownloadedData)
    {
        await DetachManagerAsync(deleteDownloadedData: deleteDownloadedData).ConfigureAwait(false);

        if (deleteDownloadedData && !string.IsNullOrWhiteSpace(_finalFilePath))
        {
            TryDeleteFileOrDirectory(_finalFilePath);
        }

        if (!string.IsNullOrWhiteSpace(_cachedTorrentFilePath))
        {
            AtomicFileWriter.TryDelete(_cachedTorrentFilePath);
        }
    }

    public Task RunAsync(CancellationToken managerShutdownToken)
    {
        Task runTask;
        lock (_stateLock)
        {
            if (_state is DownloadState.Completed or DownloadState.Canceled or DownloadState.Paused)
            {
                return Task.CompletedTask;
            }

            _stopForPause = false;
            _stopForCancel = false;
            _runCts?.Dispose();
            _runCts = CancellationTokenSource.CreateLinkedTokenSource(managerShutdownToken);
            runTask = ExecuteCoreAsync(_runCts.Token, managerShutdownToken);
            _activeRunTask = runTask;
        }

        return runTask;
    }

    private async Task ExecuteCoreAsync(CancellationToken ct, CancellationToken managerShutdownToken)
    {
        TorrentManager? tm = null;
        try
        {
            Directory.CreateDirectory(_destinationDirectory);
            SetState(DownloadState.Probing);

            tm = await EnsureTorrentManagerAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            if (tm.State is TorrentState.Stopped or TorrentState.Paused or TorrentState.Error)
            {
                await tm.StartAsync().ConfigureAwait(false);
            }

            while (!ct.IsCancellationRequested)
            {
                if (tm.Error is not null || tm.State == TorrentState.Error)
                {
                    var reason = tm.Error?.Exception?.Message ?? tm.Error?.Reason.ToString() ?? "Unknown torrent error.";
                    throw new IOException(reason);
                }

                if (tm.HasMetadata && tm.Torrent is not null)
                {
                    lock (_stateLock)
                    {
                        _fileName = tm.Torrent.Name;
                        _totalBytes = tm.Torrent.Size;
                        _fileCount = Math.Max(1, tm.Files.Count);
                        _infoHash ??= tm.InfoHashes.V1OrV2.ToHex();
                    }
                }

                if (tm.Complete && tm.HasMetadata)
                {
                    var finalPath = ResolveCompletedOutputPath(tm);
                    var totalSize = tm.Torrent?.Size ?? _totalBytes ?? 0;

                    if (!_engineHost.SeedCompletedTorrents)
                    {
                        await StopManagerSafelyAsync(tm).ConfigureAwait(false);
                    }

                    lock (_stateLock)
                    {
                        _finalFilePath = finalPath;
                        _bytesDownloaded = totalSize;
                        _totalBytes = totalSize;
                        _completedAt = DateTimeOffset.UtcNow;
                        _errorMessage = null;
                        _state = DownloadState.Completed;
                    }

                    return;
                }

                var desiredState = tm.State switch
                {
                    TorrentState.Metadata or TorrentState.Hashing or TorrentState.HashingPaused or TorrentState.FetchingHashes => DownloadState.Probing,
                    _ => DownloadState.Downloading
                };
                SetState(desiredState);

                await Task.Delay(200, ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            if (tm is not null)
            {
                await StopManagerSafelyAsync(tm).ConfigureAwait(false);
            }

            lock (_stateLock)
            {
                if (_stopForCancel)
                {
                    _state = DownloadState.Canceled;
                }
                else if (_stopForPause || managerShutdownToken.IsCancellationRequested)
                {
                    _state = DownloadState.Paused;
                }
                else
                {
                    _state = DownloadState.Paused;
                }
            }
        }
        catch (Exception ex)
        {
            if (tm is not null)
            {
                await StopManagerSafelyAsync(tm).ConfigureAwait(false);
            }

            lock (_stateLock)
            {
                _errorMessage = ex.Message;
                _state = DownloadState.Failed;
            }
        }
        finally
        {
            lock (_stateLock)
            {
                _activeRunTask = null;
                _runCts?.Dispose();
                _runCts = null;
            }
        }
    }

    private async Task<TorrentManager> EnsureTorrentManagerAsync(CancellationToken ct)
    {
        lock (_stateLock)
        {
            if (_torrentManager is not null)
            {
                return _torrentManager;
            }
        }

        var engine = await _engineHost.EnsureEngineAsync(ct).ConfigureAwait(false);
        var torrentSettings = _engineHost.CreateTorrentSettings();

        TorrentManager manager;
        if (!string.IsNullOrWhiteSpace(_cachedTorrentFilePath) && File.Exists(_cachedTorrentFilePath))
        {
            var torrent = await Torrent.LoadAsync(_cachedTorrentFilePath).ConfigureAwait(false);
            var existing = engine.Torrents.FirstOrDefault(t => t.InfoHashes == torrent.InfoHashes);
            manager = existing ?? await engine.AddAsync(torrent, _destinationDirectory, torrentSettings).ConfigureAwait(false);
        }
        else if (MagnetLink.TryParse(_sourceUrl, out var magnet))
        {
            var existing = engine.Torrents.FirstOrDefault(t => t.InfoHashes == magnet.InfoHashes);
            manager = existing ?? await engine.AddAsync(magnet, _destinationDirectory, torrentSettings).ConfigureAwait(false);
        }
        else
        {
            throw new InvalidOperationException("No valid .torrent file or magnet link is available for this torrent.");
        }

        lock (_stateLock)
        {
            _torrentManager = manager;
            _infoHash ??= manager.InfoHashes.V1OrV2.ToHex();
            if (manager.HasMetadata && manager.Torrent is not null)
            {
                _fileName = manager.Torrent.Name;
                _totalBytes = manager.Torrent.Size;
                _fileCount = Math.Max(1, manager.Files.Count);
            }
        }

        return manager;
    }

    private async Task DetachManagerAsync(bool deleteDownloadedData)
    {
        TorrentManager? tm;
        lock (_stateLock)
        {
            tm = _torrentManager;
            _torrentManager = null;
        }

        if (tm is null || !_engineHost.IsInitialized)
        {
            return;
        }

        try
        {
            await StopManagerSafelyAsync(tm).ConfigureAwait(false);
            var engine = await _engineHost.EnsureEngineAsync().ConfigureAwait(false);
            var mode = deleteDownloadedData ? RemoveMode.CacheDataAndDownloadedData : RemoveMode.CacheDataOnly;
            await engine.RemoveAsync(tm, mode).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static async Task StopManagerSafelyAsync(TorrentManager tm)
    {
        try
        {
            if (tm.State != TorrentState.Stopped)
            {
                await tm.StopAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            }
        }
        catch
        {
        }
    }

    private string ResolveCompletedOutputPath(TorrentManager tm)
    {
        if (tm.Files.Count == 1)
        {
            var singlePath = tm.Files[0].FullPath;
            if (!string.IsNullOrWhiteSpace(singlePath))
            {
                return singlePath;
            }
        }

        if (!string.IsNullOrWhiteSpace(tm.ContainingDirectory))
        {
            return tm.ContainingDirectory;
        }

        return _destinationDirectory;
    }

    private static SegmentSnapshot[] BuildPieceMapSegments(TorrentManager tm, long totalBytes)
    {
        if (totalBytes <= 0 || !tm.HasMetadata)
        {
            return [];
        }

        var bitfield = tm.Bitfield;
        var pieceCount = bitfield.Length;
        if (pieceCount <= 0)
        {
            return [];
        }

        var bucketCount = Math.Min(pieceCount, MaxVisualSegments);
        var result = new List<SegmentSnapshot>(bucketCount);

        for (var b = 0; b < bucketCount; b++)
        {
            var pieceStart = (int)((long)b * pieceCount / bucketCount);
            var pieceEnd = (int)((long)(b + 1) * pieceCount / bucketCount);
            if (pieceEnd <= pieceStart)
            {
                pieceEnd = Math.Min(pieceCount, pieceStart + 1);
            }

            var totalInBucket = pieceEnd - pieceStart;
            var completedInBucket = 0;
            for (var p = pieceStart; p < pieceEnd; p++)
            {
                if (bitfield[p])
                {
                    completedInBucket++;
                }
            }

            if (completedInBucket == 0)
            {
                continue;
            }

            var startOffset = (long)pieceStart * totalBytes / pieceCount;
            var endOffset = Math.Min(totalBytes - 1, ((long)pieceEnd * totalBytes / pieceCount) - 1);
            if (endOffset < startOffset)
            {
                continue;
            }

            var bucketSpan = endOffset - startOffset + 1;
            var currentOffset = startOffset + (long)Math.Round(bucketSpan * ((double)completedInBucket / totalInBucket));
            var isPartial = completedInBucket < totalInBucket;

            result.Add(new SegmentSnapshot(
                Id: b,
                StartOffset: startOffset,
                CurrentOffset: currentOffset,
                EndOffset: endOffset,
                IsActive: isPartial));
        }

        return [.. result];
    }

    private void SetState(DownloadState newState)
    {
        lock (_stateLock)
        {
            _state = newState;
        }
    }

    private static void TryDeleteFileOrDirectory(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
            else if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
