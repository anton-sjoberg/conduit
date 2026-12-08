using Conduit.Core.Models;
using Conduit.Core.Networking;
using Conduit.Core.Persistence;
using Conduit.Core.Utilities;
using MonoTorrent;

namespace Conduit.Core.Engine;

public sealed class DownloadManager : IAsyncDisposable
{
    private readonly ConduitHttpClientProvider _httpClientProvider;
    private readonly UrlProber _prober;
    private readonly TokenBucketRateLimiter _rateLimiter;
    private readonly SettingsStore _settingsStore;
    private readonly CatalogStore _catalogStore;
    private readonly TorrentEngineHost _torrentEngineHost;
    private readonly DownloadEngineOptions _options;
    private readonly Lock _jobsLock = new();
    private readonly List<IDownloadJob> _jobs = [];
    private readonly Dictionary<Guid, IDownloadJob> _jobMap = [];
    private readonly HashSet<Guid> _runningIds = [];
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly SemaphoreSlim _catalogSaveGate = new(1, 1);

    private ConduitSettings _settings = new();
    private bool _disposed;

    public event Action<DownloadSnapshot>? DownloadCompleted;
    public event Action<DownloadSnapshot>? DownloadFailed;
    public event Action? CatalogChanged;

    public DownloadManager(
        string? dataDirectory = null,
        DownloadEngineOptions? options = null,
        HttpMessageHandler? customHandler = null)
    {
        _options = options ?? new DownloadEngineOptions();
        _httpClientProvider = new ConduitHttpClientProvider(customHandler);
        _prober = new UrlProber(_httpClientProvider, _options.ProbeTimeout);
        _rateLimiter = new TokenBucketRateLimiter();
        _settingsStore = new SettingsStore(dataDirectory);
        _catalogStore = new CatalogStore(dataDirectory);
        _torrentEngineHost = new TorrentEngineHost(dataDirectory, _options);
    }

    public ConduitSettings Settings
    {
        get
        {
            lock (_jobsLock)
            {
                return _settings.Clone();
            }
        }
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var loadedSettings = await _settingsStore.LoadAsync(ct).ConfigureAwait(false);
        ApplySettingsInMemory(loadedSettings);
        await _torrentEngineHost.UpdateSettingsAsync(loadedSettings, ct).ConfigureAwait(false);

        var entries = await _catalogStore.LoadAsync(ct).ConfigureAwait(false);
        var restored = new List<IDownloadJob>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry.Kind == DownloadKind.Torrent)
            {
                restored.Add(new TorrentDownloadJob(entry, _torrentEngineHost));
            }
            else
            {
                var job = await DownloadJob.RestoreAsync(
                    entry,
                    _httpClientProvider,
                    _prober,
                    _rateLimiter,
                    _options,
                    ct).ConfigureAwait(false);
                restored.Add(job);
            }
        }

        lock (_jobsLock)
        {
            _jobs.Clear();
            _jobMap.Clear();
            foreach (var job in restored)
            {
                _jobs.Add(job);
                _jobMap[job.Id] = job;
            }
        }

        CatalogChanged?.Invoke();
        PumpQueue();
    }

    public async Task UpdateSettingsAsync(ConduitSettings newSettings, CancellationToken ct = default)
    {
        var sanitized = newSettings.Clone();
        ApplySettingsInMemory(sanitized);
        await _settingsStore.SaveAsync(sanitized, ct).ConfigureAwait(false);
        await _torrentEngineHost.UpdateSettingsAsync(sanitized, ct).ConfigureAwait(false);
        PumpQueue();
    }

    public Task<DownloadProbeResult> ProbeAsync(
        string url,
        IReadOnlyDictionary<string, string>? customHeaders = null,
        CancellationToken ct = default) =>
        _prober.ProbeAsync(url, customHeaders, ct);

    public async Task<TorrentProbeResult> ProbeTorrentFileAsync(string torrentFilePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(torrentFilePath) || !File.Exists(torrentFilePath))
        {
            throw new FileNotFoundException("Torrent file not found.", torrentFilePath);
        }

        ct.ThrowIfCancellationRequested();
        var torrent = await Torrent.LoadAsync(torrentFilePath).ConfigureAwait(false);
        return BuildTorrentProbeResult(torrent, torrentFilePath);
    }

    public TorrentProbeResult ProbeMagnetLink(string magnetUri)
    {
        if (!MagnetLink.TryParse(magnetUri?.Trim() ?? string.Empty, out var magnet))
        {
            throw new ArgumentException("Invalid magnet URI.", nameof(magnetUri));
        }

        var infoHash = magnet.InfoHashes.V1OrV2.ToHex();
        var displayName = !string.IsNullOrWhiteSpace(magnet.Name)
            ? magnet.Name
            : $"magnet-{infoHash[..Math.Min(12, infoHash.Length)]}";

        return new TorrentProbeResult(
            Name: displayName,
            InfoHash: infoHash,
            TotalBytes: magnet.Size,
            FileCount: 0,
            TrackerCount: magnet.AnnounceUrls?.Count ?? 0,
            IsMagnetOnly: true,
            Source: magnetUri!.Trim(),
            Files: []);
    }

    public async Task<DownloadSnapshot> EnqueueAsync(DownloadRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        ConduitSettings currentSettings;
        lock (_jobsLock)
        {
            currentSettings = _settings.Clone();
        }

        var directory = string.IsNullOrWhiteSpace(request.DestinationDirectory)
            ? currentSettings.DefaultDownloadDirectory
            : request.DestinationDirectory;

        Directory.CreateDirectory(directory);

        IDownloadJob job = request.IsTorrentRequest
            ? await CreateTorrentJobAsync(request, directory, ct).ConfigureAwait(false)
            : CreateHttpJob(request, directory, currentSettings);

        if (!request.StartImmediately)
        {
            await job.PauseAsync().ConfigureAwait(false);
        }

        lock (_jobsLock)
        {
            _jobs.Insert(0, job);
            _jobMap[job.Id] = job;
        }

        await SaveCatalogAsync(ct).ConfigureAwait(false);
        CatalogChanged?.Invoke();

        if (request.StartImmediately)
        {
            PumpQueue();
        }

        return job.GetSnapshot();
    }

    public Task<bool> TryAddDirectTorrentPeerAsync(string infoHashHex, Uri peerUri, CancellationToken ct = default) =>
        _torrentEngineHost.TryAddDirectPeerAsync(infoHashHex, peerUri, ct);

    public async Task PauseAsync(Guid id)
    {
        var job = GetJob(id);
        if (job is null)
        {
            return;
        }

        await job.PauseAsync().ConfigureAwait(false);
        await SaveCatalogAsync().ConfigureAwait(false);
        CatalogChanged?.Invoke();
        PumpQueue();
    }

    public async Task ResumeAsync(Guid id)
    {
        var job = GetJob(id);
        if (job is null)
        {
            return;
        }

        if (job.TryMarkQueued())
        {
            await SaveCatalogAsync().ConfigureAwait(false);
            CatalogChanged?.Invoke();
            PumpQueue();
        }
    }

    public async Task RestartAsync(Guid id)
    {
        var job = GetJob(id);
        if (job is null)
        {
            return;
        }

        await job.ResetForRestartAsync().ConfigureAwait(false);
        await SaveCatalogAsync().ConfigureAwait(false);
        CatalogChanged?.Invoke();
        PumpQueue();
    }

    public async Task CancelAsync(Guid id, bool deletePartialFiles = true)
    {
        var job = GetJob(id);
        if (job is null)
        {
            return;
        }

        await job.CancelAsync(deletePartialFiles).ConfigureAwait(false);
        await SaveCatalogAsync().ConfigureAwait(false);
        CatalogChanged?.Invoke();
        PumpQueue();
    }

    public async Task RemoveAsync(Guid id, bool deleteFileFromDisk = false)
    {
        var job = GetJob(id);
        if (job is null)
        {
            return;
        }

        var snapshotBefore = job.GetSnapshot();
        if (snapshotBefore.State is DownloadState.Downloading or DownloadState.Probing or DownloadState.Queued)
        {
            await job.CancelAsync(deletePartialFiles: true).ConfigureAwait(false);
        }

        await job.RemoveCleanupAsync(deleteFileFromDisk).ConfigureAwait(false);

        lock (_jobsLock)
        {
            _jobs.Remove(job);
            _jobMap.Remove(id);
        }

        await SaveCatalogAsync().ConfigureAwait(false);
        CatalogChanged?.Invoke();
        PumpQueue();
    }

    public async Task PauseAllAsync()
    {
        List<IDownloadJob> toPause;
        lock (_jobsLock)
        {
            toPause = _jobs
                .Where(j => j.State is DownloadState.Downloading or DownloadState.Probing or DownloadState.Queued)
                .ToList();
        }

        await Task.WhenAll(toPause.Select(j => j.PauseAsync())).ConfigureAwait(false);
        await SaveCatalogAsync().ConfigureAwait(false);
        CatalogChanged?.Invoke();
    }

    public async Task ResumeAllAsync()
    {
        lock (_jobsLock)
        {
            foreach (var job in _jobs)
            {
                if (job.State is DownloadState.Paused or DownloadState.Failed)
                {
                    job.TryMarkQueued();
                }
            }
        }

        await SaveCatalogAsync().ConfigureAwait(false);
        CatalogChanged?.Invoke();
        PumpQueue();
    }

    public async Task ClearCompletedAsync()
    {
        List<IDownloadJob> removed;
        lock (_jobsLock)
        {
            removed = _jobs.Where(j => j.State is DownloadState.Completed or DownloadState.Canceled).ToList();
            foreach (var job in removed)
            {
                _jobs.Remove(job);
                _jobMap.Remove(job.Id);
            }
        }

        foreach (var job in removed)
        {
            await job.RemoveCleanupAsync(deleteDownloadedData: false).ConfigureAwait(false);
        }

        await SaveCatalogAsync().ConfigureAwait(false);
        CatalogChanged?.Invoke();
    }

    public IReadOnlyList<DownloadSnapshot> GetSnapshots()
    {
        List<IDownloadJob> copy;
        lock (_jobsLock)
        {
            copy = [.. _jobs];
        }

        var result = new List<DownloadSnapshot>(copy.Count);
        foreach (var job in copy)
        {
            result.Add(job.GetSnapshot());
        }

        return result;
    }

    public DownloadSnapshot? GetSnapshot(Guid id) => GetJob(id)?.GetSnapshot();

    public async Task<DownloadSnapshot> WaitForCompletionAsync(Guid id, CancellationToken ct = default)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var snap = GetSnapshot(id) ?? throw new KeyNotFoundException($"Download {id} not found.");
            if (snap.State is DownloadState.Completed or DownloadState.Failed or DownloadState.Canceled)
            {
                return snap;
            }

            await Task.Delay(25, ct).ConfigureAwait(false);
        }
    }

    private DownloadJob CreateHttpJob(DownloadRequest request, string directory, ConduitSettings currentSettings)
    {
        if (string.IsNullOrWhiteSpace(request.Url))
        {
            throw new ArgumentException("Download URL cannot be empty.", nameof(request));
        }

        var initialFileName = !string.IsNullOrWhiteSpace(request.FileNameOverride)
            ? request.FileNameOverride
            : request.PrefetchedProbe?.FileName
              ?? (Uri.TryCreate(request.Url, UriKind.Absolute, out var uri)
                  ? FileNameSanitizer.ExtractFromUri(uri) ?? "download.bin"
                  : "download.bin");

        var connections = Math.Clamp(
            request.ConnectionCount ?? currentSettings.DefaultConnectionsPerDownload,
            1,
            16);

        return new DownloadJob(
            Guid.NewGuid(),
            request.Url.Trim(),
            directory,
            initialFileName,
            connections,
            request.CustomHeaders,
            request.PrefetchedProbe,
            _httpClientProvider,
            _prober,
            _rateLimiter,
            _options);
    }

    private async Task<TorrentDownloadJob> CreateTorrentJobAsync(DownloadRequest request, string directory, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        Directory.CreateDirectory(_torrentEngineHost.TorrentsStorageDirectory);

        var sourceTorrentPath = !string.IsNullOrWhiteSpace(request.TorrentFilePath)
            ? request.TorrentFilePath.Trim().Trim('"')
            : (DownloadRequest.IsLocalTorrentPath(request.Url) ? request.Url.Trim().Trim('"') : null);

        if (request.TorrentBytes is { Length: > 0 } || !string.IsNullOrWhiteSpace(sourceTorrentPath))
        {
            var cachedPath = Path.Combine(_torrentEngineHost.TorrentsStorageDirectory, $"{id:N}.torrent");
            if (request.TorrentBytes is { Length: > 0 })
            {
                await File.WriteAllBytesAsync(cachedPath, request.TorrentBytes, ct).ConfigureAwait(false);
            }
            else if (sourceTorrentPath is not null)
            {
                File.Copy(sourceTorrentPath, cachedPath, overwrite: true);
            }

            var torrent = await Torrent.LoadAsync(cachedPath).ConfigureAwait(false);
            var infoHash = torrent.InfoHashes.V1OrV2.ToHex();
            var magnetLink = new MagnetLink(torrent.InfoHashes, torrent.Name);
            var sourceDisplay = !string.IsNullOrWhiteSpace(request.Url) && DownloadRequest.IsMagnetUri(request.Url)
                ? request.Url.Trim()
                : magnetLink.ToV1String();

            var displayName = !string.IsNullOrWhiteSpace(request.FileNameOverride)
                ? request.FileNameOverride
                : torrent.Name;

            return new TorrentDownloadJob(
                id,
                sourceDisplay,
                cachedPath,
                directory,
                displayName,
                infoHash,
                torrent.Size,
                torrent.Files.Count,
                _torrentEngineHost);
        }

        var magnetUri = request.Url.Trim();
        var probe = request.PrefetchedTorrentProbe ?? ProbeMagnetLink(magnetUri);
        var magnetName = !string.IsNullOrWhiteSpace(request.FileNameOverride)
            ? request.FileNameOverride
            : probe.Name;

        return new TorrentDownloadJob(
            id,
            magnetUri,
            cachedTorrentFilePath: null,
            directory,
            magnetName,
            probe.InfoHash,
            probe.TotalBytes,
            Math.Max(1, probe.FileCount),
            _torrentEngineHost);
    }

    private static TorrentProbeResult BuildTorrentProbeResult(Torrent torrent, string source)
    {
        var files = torrent.Files
            .Select(f => new TorrentFilePreview(f.Path, f.Length))
            .ToList();

        var trackerCount = torrent.AnnounceUrls.Sum(tier => tier.Count);

        return new TorrentProbeResult(
            Name: torrent.Name,
            InfoHash: torrent.InfoHashes.V1OrV2.ToHex(),
            TotalBytes: torrent.Size,
            FileCount: files.Count,
            TrackerCount: trackerCount,
            IsMagnetOnly: false,
            Source: source,
            Files: files);
    }

    private void ApplySettingsInMemory(ConduitSettings settings)
    {
        lock (_jobsLock)
        {
            _settings = settings;
        }

        _rateLimiter.SetLimit(settings.IsSpeedLimitEnabled ? settings.SpeedLimitBytesPerSecond : 0);
    }

    private void PumpQueue()
    {
        if (_disposed || _shutdownCts.IsCancellationRequested)
        {
            return;
        }

        List<IDownloadJob> toStart = [];
        lock (_jobsLock)
        {
            var maxConcurrent = Math.Clamp(_settings.MaxConcurrentDownloads, 1, 10);
            if (_runningIds.Count >= maxConcurrent)
            {
                return;
            }

            for (var i = _jobs.Count - 1; i >= 0 && _runningIds.Count < maxConcurrent; i--)
            {
                var job = _jobs[i];
                if (job.State == DownloadState.Queued && _runningIds.Add(job.Id))
                {
                    toStart.Add(job);
                }
            }
        }

        foreach (var job in toStart)
        {
            _ = RunJobAndNotifyAsync(job);
        }
    }

    private async Task RunJobAndNotifyAsync(IDownloadJob job)
    {
        try
        {
            await job.RunAsync(_shutdownCts.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_jobsLock)
            {
                _runningIds.Remove(job.Id);
            }

            var snapshot = job.GetSnapshot();
            await SaveCatalogAsync().ConfigureAwait(false);
            CatalogChanged?.Invoke();

            if (snapshot.State == DownloadState.Completed)
            {
                DownloadCompleted?.Invoke(snapshot);
            }
            else if (snapshot.State == DownloadState.Failed)
            {
                DownloadFailed?.Invoke(snapshot);
            }

            PumpQueue();
        }
    }

    private IDownloadJob? GetJob(Guid id)
    {
        lock (_jobsLock)
        {
            return _jobMap.GetValueOrDefault(id);
        }
    }

    private async Task SaveCatalogAsync(CancellationToken ct = default)
    {
        await _catalogSaveGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<DownloadCatalogEntry> entries;
            lock (_jobsLock)
            {
                entries = _jobs.Select(j => j.ToCatalogEntry()).ToList();
            }

            await _catalogStore.SaveAsync(entries, ct).ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            _catalogSaveGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _shutdownCts.CancelAsync().ConfigureAwait(false);

        List<IDownloadJob> jobsCopy;
        lock (_jobsLock)
        {
            jobsCopy = [.. _jobs];
        }

        await Task.WhenAll(jobsCopy.Select(j => j.PauseAsync())).ConfigureAwait(false);
        await SaveCatalogAsync().ConfigureAwait(false);

        await _torrentEngineHost.DisposeAsync().ConfigureAwait(false);
        _httpClientProvider.Dispose();
        _shutdownCts.Dispose();
        _catalogSaveGate.Dispose();
    }
}
