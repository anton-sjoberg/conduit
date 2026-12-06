using Conduit.Core.Models;
using Conduit.Core.Networking;
using Conduit.Core.Persistence;
using Conduit.Core.Utilities;

namespace Conduit.Core.Engine;

public sealed class DownloadManager : IAsyncDisposable
{
    private readonly ConduitHttpClientProvider _httpClientProvider;
    private readonly UrlProber _prober;
    private readonly TokenBucketRateLimiter _rateLimiter;
    private readonly SettingsStore _settingsStore;
    private readonly CatalogStore _catalogStore;
    private readonly DownloadEngineOptions _options;
    private readonly Lock _jobsLock = new();
    private readonly List<DownloadJob> _jobs = [];
    private readonly Dictionary<Guid, DownloadJob> _jobMap = [];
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

        var entries = await _catalogStore.LoadAsync(ct).ConfigureAwait(false);
        var restored = new List<DownloadJob>(entries.Count);
        foreach (var entry in entries)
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
        PumpQueue();
    }

    public Task<DownloadProbeResult> ProbeAsync(
        string url,
        IReadOnlyDictionary<string, string>? customHeaders = null,
        CancellationToken ct = default) =>
        _prober.ProbeAsync(url, customHeaders, ct);

    public async Task<DownloadSnapshot> EnqueueAsync(DownloadRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Url))
        {
            throw new ArgumentException("Download URL cannot be empty.", nameof(request));
        }

        ConduitSettings currentSettings;
        lock (_jobsLock)
        {
            currentSettings = _settings.Clone();
        }

        var directory = string.IsNullOrWhiteSpace(request.DestinationDirectory)
            ? currentSettings.DefaultDownloadDirectory
            : request.DestinationDirectory;

        Directory.CreateDirectory(directory);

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

        var job = new DownloadJob(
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
        else if (snapshotBefore.State != DownloadState.Completed)
        {
            AtomicFileWriter.TryDelete(snapshotBefore.TempFilePath);
            AtomicFileWriter.TryDelete(snapshotBefore.TempFilePath + ".state");
        }

        if (deleteFileFromDisk && !string.IsNullOrWhiteSpace(snapshotBefore.FinalFilePath))
        {
            AtomicFileWriter.TryDelete(snapshotBefore.FinalFilePath);
        }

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
        List<DownloadJob> toPause;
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
        lock (_jobsLock)
        {
            var removed = _jobs.Where(j => j.State is DownloadState.Completed or DownloadState.Canceled).ToList();
            foreach (var job in removed)
            {
                _jobs.Remove(job);
                _jobMap.Remove(job.Id);
            }
        }

        await SaveCatalogAsync().ConfigureAwait(false);
        CatalogChanged?.Invoke();
    }

    public IReadOnlyList<DownloadSnapshot> GetSnapshots()
    {
        List<DownloadJob> copy;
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

        List<DownloadJob> toStart = [];
        lock (_jobsLock)
        {
            var maxConcurrent = Math.Clamp(_settings.MaxConcurrentDownloads, 1, 10);
            if (_runningIds.Count >= maxConcurrent)
            {
                return;
            }

            // Start oldest queued items first (FIFO), since newest are inserted at index 0.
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

    private async Task RunJobAndNotifyAsync(DownloadJob job)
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

    private DownloadJob? GetJob(Guid id)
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
            // Catalog persistence is best-effort on transient I/O errors.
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

        List<DownloadJob> jobsCopy;
        lock (_jobsLock)
        {
            jobsCopy = [.. _jobs];
        }

        await Task.WhenAll(jobsCopy.Select(j => j.PauseAsync())).ConfigureAwait(false);
        await SaveCatalogAsync().ConfigureAwait(false);

        _httpClientProvider.Dispose();
        _shutdownCts.Dispose();
        _catalogSaveGate.Dispose();
    }
}
