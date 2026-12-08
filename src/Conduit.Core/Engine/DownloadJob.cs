using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using Conduit.Core.Models;
using Conduit.Core.Networking;
using Conduit.Core.Persistence;
using Conduit.Core.Utilities;
using Microsoft.Win32.SafeHandles;

namespace Conduit.Core.Engine;

internal sealed class DownloadRestartRequiredException(string message) : Exception(message);

internal sealed class DownloadJob : IDownloadJob
{
    private enum StopReason
    {
        None,
        Pause,
        Cancel
    }

    private readonly ConduitHttpClientProvider _httpClientProvider;
    private readonly UrlProber _prober;
    private readonly TokenBucketRateLimiter _rateLimiter;
    private readonly DownloadEngineOptions _options;
    private readonly SpeedMeter _speedMeter = new();
    private readonly Lock _stateLock = new();
    private readonly Lock _segmentLock = new();
    private readonly List<SegmentState> _segments = [];
    private int _nextSegmentId;

    private CancellationTokenSource? _runCts;
    private Task? _activeRunTask;
    private StopReason _stopReason;

    private DownloadState _state;
    private long _bytesDownloaded;
    private long? _totalBytes;
    private bool _supportsRanges;
    private string _resolvedUrl;
    private string _fileName;
    private string _destinationDirectory;
    private string _tempFilePath;
    private string _stateFilePath;
    private string? _finalFilePath;
    private string? _eTag;
    private DateTimeOffset? _lastModified;
    private string? _errorMessage;
    private bool _requiresRestart;
    private DateTimeOffset? _completedAt;
    private int _connectionCount;
    private bool _hasInitializedTempFile;
    private DownloadProbeResult? _prefetchedProbe;

    public Guid Id { get; }
    public DownloadKind Kind => DownloadKind.Http;
    public string Url { get; }
    public DateTimeOffset CreatedAt { get; }
    public Dictionary<string, string>? CustomHeaders { get; }

    public DownloadJob(
        Guid id,
        string url,
        string destinationDirectory,
        string fileName,
        int connectionCount,
        IReadOnlyDictionary<string, string>? customHeaders,
        DownloadProbeResult? prefetchedProbe,
        ConduitHttpClientProvider httpClientProvider,
        UrlProber prober,
        TokenBucketRateLimiter rateLimiter,
        DownloadEngineOptions options)
    {
        Id = id;
        Url = url;
        _resolvedUrl = prefetchedProbe?.ResolvedUrl ?? url;
        _destinationDirectory = destinationDirectory;
        _fileName = FileNameSanitizer.Sanitize(fileName);
        _connectionCount = Math.Clamp(connectionCount, 1, 16);
        CustomHeaders = customHeaders is not null ? new Dictionary<string, string>(customHeaders, StringComparer.OrdinalIgnoreCase) : null;
        _prefetchedProbe = prefetchedProbe;
        _httpClientProvider = httpClientProvider;
        _prober = prober;
        _rateLimiter = rateLimiter;
        _options = options;
        CreatedAt = DateTimeOffset.UtcNow;
        _state = DownloadState.Queued;

        var reservedBase = FileNameSanitizer.GetUniqueFilePath(_destinationDirectory, _fileName, reserveConduitTemp: true);
        _fileName = Path.GetFileName(reservedBase);
        _tempFilePath = reservedBase + ".conduit";
        _stateFilePath = reservedBase + ".conduit.state";

        if (prefetchedProbe is not null)
        {
            _totalBytes = prefetchedProbe.TotalBytes;
            _supportsRanges = prefetchedProbe.SupportsRanges;
            _eTag = prefetchedProbe.ETag;
            _lastModified = prefetchedProbe.LastModified;
        }
    }

    private DownloadJob(
        DownloadCatalogEntry entry,
        DownloadStateFile? stateFile,
        ConduitHttpClientProvider httpClientProvider,
        UrlProber prober,
        TokenBucketRateLimiter rateLimiter,
        DownloadEngineOptions options)
    {
        Id = entry.Id;
        Url = entry.Url;
        _resolvedUrl = string.IsNullOrWhiteSpace(entry.ResolvedUrl) ? entry.Url : entry.ResolvedUrl;
        _fileName = FileNameSanitizer.Sanitize(entry.FileName);
        _destinationDirectory = entry.DestinationDirectory;
        _finalFilePath = entry.FinalFilePath;
        _tempFilePath = string.IsNullOrWhiteSpace(entry.TempFilePath)
            ? Path.Combine(_destinationDirectory, _fileName + ".conduit")
            : entry.TempFilePath;
        _stateFilePath = string.IsNullOrWhiteSpace(entry.StateFilePath)
            ? _tempFilePath + ".state"
            : entry.StateFilePath;
        _totalBytes = stateFile?.TotalBytes ?? entry.TotalBytes;
        _supportsRanges = stateFile?.SupportsRanges ?? entry.SupportsRanges;
        _eTag = stateFile?.ETag ?? entry.ETag;
        _lastModified = stateFile?.LastModified ?? entry.LastModified;
        _connectionCount = Math.Clamp(stateFile?.ConnectionCount ?? entry.ConnectionCount, 1, 16);
        _errorMessage = entry.ErrorMessage;
        _requiresRestart = entry.RequiresRestart;
        CreatedAt = entry.CreatedAt == default ? DateTimeOffset.UtcNow : entry.CreatedAt;
        _completedAt = entry.CompletedAt;
        CustomHeaders = stateFile?.CustomHeaders ?? entry.CustomHeaders;
        _httpClientProvider = httpClientProvider;
        _prober = prober;
        _rateLimiter = rateLimiter;
        _options = options;

        if (stateFile is not null && stateFile.Segments.Count > 0 && File.Exists(_tempFilePath))
        {
            _hasInitializedTempFile = true;
            long downloaded = 0;
            foreach (var ps in stateFile.Segments)
            {
                var seg = new SegmentState(ps.Id, ps.StartOffset, ps.EndOffset, ps.CurrentOffset);
                _segments.Add(seg);
                _nextSegmentId = Math.Max(_nextSegmentId, ps.Id + 1);
                downloaded += Math.Clamp(seg.CurrentOffset - seg.StartOffset, 0, Math.Max(0, seg.EndOffset - seg.StartOffset + 1));
            }

            _bytesDownloaded = downloaded;
        }
        else
        {
            _bytesDownloaded = entry.BytesDownloaded;
            _hasInitializedTempFile = false;
        }

        _state = entry.State switch
        {
            DownloadState.Downloading or DownloadState.Probing => DownloadState.Paused,
            _ => entry.State
        };
    }

    public static async Task<DownloadJob> RestoreAsync(
        DownloadCatalogEntry entry,
        ConduitHttpClientProvider httpClientProvider,
        UrlProber prober,
        TokenBucketRateLimiter rateLimiter,
        DownloadEngineOptions options,
        CancellationToken ct)
    {
        DownloadStateFile? stateFile = null;
        if (entry.State is not DownloadState.Completed and not DownloadState.Canceled &&
            !string.IsNullOrWhiteSpace(entry.StateFilePath) &&
            File.Exists(entry.StateFilePath))
        {
            try
            {
                stateFile = await AtomicFileWriter.ReadJsonAsync(entry.StateFilePath, ConduitJsonContext.Default.DownloadStateFile, ct).ConfigureAwait(false);
            }
            catch
            {
                stateFile = null;
            }
        }

        return new DownloadJob(entry, stateFile, httpClientProvider, prober, rateLimiter, options);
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
        SegmentSnapshot[] segmentSnapshots;
        int activeConnections = 0;
        lock (_segmentLock)
        {
            segmentSnapshots = new SegmentSnapshot[_segments.Count];
            for (var i = 0; i < _segments.Count; i++)
            {
                var snap = _segments[i].ToSnapshot();
                segmentSnapshots[i] = snap;
                if (snap.IsActive)
                {
                    activeConnections++;
                }
            }
        }

        lock (_stateLock)
        {
            var downloaded = Interlocked.Read(ref _bytesDownloaded);
            var total = _totalBytes;
            var speed = _state == DownloadState.Downloading ? _speedMeter.GetSpeedBytesPerSecond() : 0;

            double ratio = _state == DownloadState.Completed
                ? 1.0
                : (total is > 0 ? Math.Clamp((double)downloaded / total.Value, 0.0, 1.0) : 0.0);

            TimeSpan? eta = null;
            if (_state == DownloadState.Downloading && total is > 0 && speed > 1.0)
            {
                var remaining = Math.Max(0, total.Value - downloaded);
                var etaSeconds = remaining / speed;
                if (etaSeconds < TimeSpan.MaxValue.TotalSeconds - 1)
                {
                    eta = TimeSpan.FromSeconds(etaSeconds);
                }
            }

            if (_state == DownloadState.Downloading && activeConnections == 0 && segmentSnapshots.Length == 0)
            {
                activeConnections = 1;
            }

            return new DownloadSnapshot(
                Id: Id,
                Url: Url,
                ResolvedUrl: _resolvedUrl,
                FileName: _fileName,
                DestinationDirectory: _destinationDirectory,
                FinalFilePath: _finalFilePath,
                TempFilePath: _tempFilePath,
                State: _state,
                BytesDownloaded: downloaded,
                TotalBytes: total,
                ProgressRatio: ratio,
                SpeedBytesPerSecond: speed,
                EstimatedTimeRemaining: eta,
                SupportsRanges: _supportsRanges,
                ConnectionCount: _connectionCount,
                ActiveConnections: activeConnections,
                ETag: _eTag,
                LastModified: _lastModified,
                ErrorMessage: _errorMessage,
                RequiresRestart: _requiresRestart,
                CreatedAt: CreatedAt,
                CompletedAt: _completedAt,
                Segments: segmentSnapshots,
                CustomHeaders: CustomHeaders);
        }
    }

    public DownloadCatalogEntry ToCatalogEntry()
    {
        lock (_stateLock)
        {
            return new DownloadCatalogEntry
            {
                Id = Id,
                Url = Url,
                ResolvedUrl = _resolvedUrl,
                FileName = _fileName,
                DestinationDirectory = _destinationDirectory,
                FinalFilePath = _finalFilePath,
                TempFilePath = _tempFilePath,
                StateFilePath = _stateFilePath,
                State = _state,
                BytesDownloaded = Interlocked.Read(ref _bytesDownloaded),
                TotalBytes = _totalBytes,
                SupportsRanges = _supportsRanges,
                ConnectionCount = _connectionCount,
                ETag = _eTag,
                LastModified = _lastModified,
                ErrorMessage = _errorMessage,
                RequiresRestart = _requiresRestart,
                CreatedAt = CreatedAt,
                CompletedAt = _completedAt,
                CustomHeaders = CustomHeaders
            };
        }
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
            _requiresRestart = false;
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
                _speedMeter.Reset();
                return;
            }

            _stopReason = StopReason.Pause;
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
                // RunAsync already transitions state cleanly.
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

            _stopReason = StopReason.Cancel;
            _runCts?.Cancel();
            runTask = _activeRunTask;

            if (runTask is null)
            {
                _state = DownloadState.Canceled;
                _speedMeter.Reset();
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
                // RunAsync already transitions state cleanly.
            }
        }

        if (deletePartialFiles)
        {
            AtomicFileWriter.TryDelete(_tempFilePath);
            AtomicFileWriter.TryDelete(_stateFilePath);
            lock (_segmentLock)
            {
                _segments.Clear();
            }

            Interlocked.Exchange(ref _bytesDownloaded, 0);
            _hasInitializedTempFile = false;
        }
    }

    public async Task ResetForRestartAsync()
    {
        await PauseAsync().ConfigureAwait(false);

        AtomicFileWriter.TryDelete(_tempFilePath);
        AtomicFileWriter.TryDelete(_stateFilePath);

        lock (_segmentLock)
        {
            _segments.Clear();
            _nextSegmentId = 0;
        }

        lock (_stateLock)
        {
            Interlocked.Exchange(ref _bytesDownloaded, 0);
            _hasInitializedTempFile = false;
            _errorMessage = null;
            _requiresRestart = false;
            _completedAt = null;
            _finalFilePath = null;
            _eTag = null;
            _lastModified = null;
            _prefetchedProbe = null;
            _state = DownloadState.Queued;
            _speedMeter.Reset();
        }
    }

    public Task RemoveCleanupAsync(bool deleteDownloadedData)
    {
        var snap = GetSnapshot();
        if (snap.State != DownloadState.Completed)
        {
            AtomicFileWriter.TryDelete(snap.TempFilePath);
            AtomicFileWriter.TryDelete(snap.TempFilePath + ".state");
        }

        if (deleteDownloadedData && !string.IsNullOrWhiteSpace(snap.FinalFilePath))
        {
            AtomicFileWriter.TryDelete(snap.FinalFilePath);
        }

        return Task.CompletedTask;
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

            _stopReason = StopReason.None;
            _runCts?.Dispose();
            _runCts = CancellationTokenSource.CreateLinkedTokenSource(managerShutdownToken);
            runTask = ExecuteCoreAsync(_runCts.Token, managerShutdownToken);
            _activeRunTask = runTask;
        }

        return runTask;
    }

    private async Task ExecuteCoreAsync(CancellationToken ct, CancellationToken managerShutdownToken)
    {
        try
        {
            Directory.CreateDirectory(_destinationDirectory);
            SetState(DownloadState.Probing);

            var isResumingExisting = _hasInitializedTempFile && File.Exists(_tempFilePath) && HasSegments();
            if (isResumingExisting)
            {
                await ValidateResumeProbeAsync(ct).ConfigureAwait(false);
            }
            else
            {
                await InitializeFromProbeAsync(ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();

            SetState(DownloadState.Downloading);

            var totalBytes = _totalBytes;
            if (totalBytes == 0)
            {
                await CompleteZeroByteFileAsync(ct).ConfigureAwait(false);
                return;
            }

            if (_supportsRanges && totalBytes is > 0)
            {
                await RunSegmentedDownloadAsync(totalBytes.Value, ct).ConfigureAwait(false);
            }
            else
            {
                await RunSingleStreamDownloadAsync(ct).ConfigureAwait(false);
            }

            FinalizeCompletedFile();
        }
        catch (OperationCanceledException)
        {
            await SaveStateCheckpointAsync().ConfigureAwait(false);
            lock (_stateLock)
            {
                _speedMeter.Reset();
                if (_stopReason == StopReason.Cancel)
                {
                    _state = DownloadState.Canceled;
                }
                else if (_stopReason == StopReason.Pause || managerShutdownToken.IsCancellationRequested)
                {
                    _state = DownloadState.Paused;
                }
                else
                {
                    _state = DownloadState.Paused;
                }
            }
        }
        catch (DownloadRestartRequiredException ex)
        {
            await SaveStateCheckpointAsync().ConfigureAwait(false);
            lock (_stateLock)
            {
                _speedMeter.Reset();
                _errorMessage = ex.Message;
                _requiresRestart = true;
                _state = DownloadState.Failed;
            }
        }
        catch (Exception ex)
        {
            await SaveStateCheckpointAsync().ConfigureAwait(false);
            lock (_stateLock)
            {
                _speedMeter.Reset();
                _errorMessage = ex.Message;
                _state = DownloadState.Failed;
            }
        }
        finally
        {
            lock (_segmentLock)
            {
                foreach (var seg in _segments)
                {
                    seg.IsActive = false;
                }
            }

            lock (_stateLock)
            {
                _activeRunTask = null;
                _runCts?.Dispose();
                _runCts = null;
            }
        }
    }

    private async Task InitializeFromProbeAsync(CancellationToken ct)
    {
        var probe = _prefetchedProbe ?? await _prober.ProbeAsync(Url, CustomHeaders, ct).ConfigureAwait(false);
        _prefetchedProbe = null;

        lock (_stateLock)
        {
            _resolvedUrl = probe.ResolvedUrl;
            _totalBytes = probe.TotalBytes;
            _supportsRanges = probe.SupportsRanges;
            _eTag = probe.ETag;
            _lastModified = probe.LastModified;

            if (string.Equals(_fileName, "download.bin", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(probe.FileName, "download.bin", StringComparison.OrdinalIgnoreCase))
            {
                var reservedBase = FileNameSanitizer.GetUniqueFilePath(_destinationDirectory, probe.FileName, reserveConduitTemp: true);
                _fileName = Path.GetFileName(reservedBase);
                _tempFilePath = reservedBase + ".conduit";
                _stateFilePath = reservedBase + ".conduit.state";
            }
        }

        if (probe.SupportsRanges && probe.TotalBytes is > 0)
        {
            InitializeSegments(probe.TotalBytes.Value);
        }
    }

    private async Task ValidateResumeProbeAsync(CancellationToken ct)
    {
        var probe = await _prober.ProbeAsync(_resolvedUrl, CustomHeaders, ct).ConfigureAwait(false);

        if (!probe.SupportsRanges)
        {
            throw new DownloadRestartRequiredException(
                "The server no longer supports byte-range resume for this resource. Restart download from scratch.");
        }

        if (_totalBytes.HasValue && probe.TotalBytes.HasValue && probe.TotalBytes.Value != _totalBytes.Value)
        {
            throw new DownloadRestartRequiredException(
                "Remote file size changed since download started. Restart download from scratch.");
        }

        if (!string.IsNullOrWhiteSpace(_eTag) &&
            !string.IsNullOrWhiteSpace(probe.ETag) &&
            !string.Equals(_eTag, probe.ETag, StringComparison.Ordinal))
        {
            throw new DownloadRestartRequiredException(
                "Remote file ETag changed since download started. Restart download from scratch.");
        }

        if (_lastModified.HasValue &&
            probe.LastModified.HasValue &&
            probe.LastModified.Value != _lastModified.Value)
        {
            throw new DownloadRestartRequiredException(
                "Remote file Last-Modified timestamp changed since download started. Restart download from scratch.");
        }

        lock (_stateLock)
        {
            _resolvedUrl = probe.ResolvedUrl;
            _eTag ??= probe.ETag;
            _lastModified ??= probe.LastModified;
        }
    }

    private void InitializeSegments(long totalBytes)
    {
        var segmentCount = totalBytes > _options.MultiSegmentThresholdBytes
            ? Math.Clamp(_connectionCount, 1, 16)
            : 1;

        var chunkSize = totalBytes / segmentCount;
        lock (_segmentLock)
        {
            _segments.Clear();
            _nextSegmentId = 0;

            long offset = 0;
            for (var i = 0; i < segmentCount; i++)
            {
                var end = i == segmentCount - 1 ? totalBytes - 1 : offset + chunkSize - 1;
                _segments.Add(new SegmentState(_nextSegmentId++, offset, end));
                offset = end + 1;
            }
        }

        Interlocked.Exchange(ref _bytesDownloaded, 0);
    }

    private async Task RunSegmentedDownloadAsync(long totalBytes, CancellationToken ct)
    {
        EnsureDiskSpaceAvailable(totalBytes);

        using var fileHandle = File.OpenHandle(
            _tempFilePath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.Read,
            FileOptions.Asynchronous | FileOptions.RandomAccess);

        if (RandomAccess.GetLength(fileHandle) != totalBytes)
        {
            RandomAccess.SetLength(fileHandle, totalBytes);
        }

        _hasInitializedTempFile = true;
        await SaveStateCheckpointAsync().ConfigureAwait(false);

        using var workerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var checkpointCts = CancellationTokenSource.CreateLinkedTokenSource(workerCts.Token);

        var checkpointTask = RunCheckpointLoopAsync(checkpointCts.Token);

        var workerCount = totalBytes > _options.MultiSegmentThresholdBytes
            ? Math.Clamp(_connectionCount, 1, 16)
            : 1;

        var workerTasks = new Task[workerCount];
        Exception? firstFailure = null;
        var failureLock = new Lock();

        for (var i = 0; i < workerCount; i++)
        {
            workerTasks[i] = Task.Run(async () =>
            {
                try
                {
                    await WorkerLoopAsync(fileHandle, workerCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (workerCts.IsCancellationRequested)
                {
                    // Propagated below if canceled externally or by sibling failure.
                }
                catch (Exception ex)
                {
                    lock (failureLock)
                    {
                        firstFailure ??= ex;
                    }

                    await workerCts.CancelAsync().ConfigureAwait(false);
                }
            }, CancellationToken.None);
        }

        await Task.WhenAll(workerTasks).ConfigureAwait(false);

        await checkpointCts.CancelAsync().ConfigureAwait(false);
        try
        {
            await checkpointTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        if (firstFailure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
        }

        ct.ThrowIfCancellationRequested();

        VerifySegmentsComplete(totalBytes);
    }

    private async Task WorkerLoopAsync(SafeFileHandle fileHandle, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var segment = AcquireOrStealSegment();
            if (segment is null)
            {
                return;
            }

            try
            {
                await DownloadSegmentWithRetryAsync(fileHandle, segment, ct).ConfigureAwait(false);
            }
            finally
            {
                lock (_segmentLock)
                {
                    segment.IsActive = false;
                    segment.ReservedEndOffset = segment.CurrentOffset;
                    if (segment.CurrentOffset > segment.EndOffset)
                    {
                        segment.IsCompleted = true;
                    }
                }
            }
        }
    }

    private SegmentState? AcquireOrStealSegment()
    {
        lock (_segmentLock)
        {
            // 1. Prefer any unassigned, incomplete segment (initial segments or resumed segments).
            foreach (var seg in _segments)
            {
                if (!seg.IsActive && !seg.IsCompleted && seg.CurrentOffset <= seg.EndOffset)
                {
                    seg.IsActive = true;
                    seg.ReservedEndOffset = seg.CurrentOffset;
                    return seg;
                }
            }

            // 2. Dynamic work-stealing: find active donor with largest remaining unreserved byte count.
            SegmentState? donor = null;
            long maxRemaining = 0;

            foreach (var seg in _segments)
            {
                if (!seg.IsActive || seg.IsCompleted)
                {
                    continue;
                }

                var remaining = seg.RemainingUnreservedBytes;
                if (remaining > maxRemaining)
                {
                    maxRemaining = remaining;
                    donor = seg;
                }
            }

            if (donor is null || maxRemaining <= _options.MinStealRemainingBytes)
            {
                return null;
            }

            var effectiveStart = Math.Max(donor.CurrentOffset, donor.ReservedEndOffset);
            var midpoint = effectiveStart + (maxRemaining / 2) - 1;
            var oldEnd = donor.EndOffset;

            if (midpoint < effectiveStart || midpoint >= oldEnd)
            {
                return null;
            }

            donor.EndOffset = midpoint;

            var stolen = new SegmentState(_nextSegmentId++, midpoint + 1, oldEnd)
            {
                IsActive = true
            };
            _segments.Add(stolen);
            return stolen;
        }
    }

    private async Task DownloadSegmentWithRetryAsync(SafeFileHandle fileHandle, SegmentState segment, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(_options.BufferSizeBytes);
        try
        {
            var attempt = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                long rangeStart;
                long rangeEnd;
                lock (_segmentLock)
                {
                    if (segment.CurrentOffset > segment.EndOffset)
                    {
                        segment.IsCompleted = true;
                        return;
                    }

                    rangeStart = segment.CurrentOffset;
                    rangeEnd = segment.EndOffset;
                }

                try
                {
                    using var request = ConduitHttpClientProvider.CreateRequest(HttpMethod.Get, _resolvedUrl, CustomHeaders);
                    request.Headers.Range = new RangeHeaderValue(rangeStart, rangeEnd);

                    using var headerTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    headerTimeoutCts.CancelAfter(_options.ReadTimeout);

                    using var response = await _httpClientProvider.Client
                        .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerTimeoutCts.Token)
                        .ConfigureAwait(false);

                    if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                    {
                        throw new DownloadRestartRequiredException(
                            "Server returned HTTP 416 Range Not Satisfiable. The remote file may have changed.");
                    }

                    if (IsTransientStatus(response.StatusCode))
                    {
                        throw new TransientHttpException(
                            $"Server returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).",
                            GetRetryAfterDelay(response));
                    }

                    if (response.StatusCode != HttpStatusCode.PartialContent)
                    {
                        if (response.StatusCode == HttpStatusCode.OK && rangeStart > 0)
                        {
                            throw new DownloadRestartRequiredException(
                                "Server ignored byte-range request and returned full content. Restart download from scratch.");
                        }

                        response.EnsureSuccessStatusCode();
                    }

                    var responseEtag = response.Headers.ETag?.ToString();
                    if (!string.IsNullOrWhiteSpace(_eTag) &&
                        !string.IsNullOrWhiteSpace(responseEtag) &&
                        !string.Equals(_eTag, responseEtag, StringComparison.Ordinal))
                    {
                        throw new DownloadRestartRequiredException(
                            "Remote file ETag changed during download. Restart download from scratch.");
                    }

                    await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();

                        long remaining;
                        lock (_segmentLock)
                        {
                            remaining = segment.EndOffset - segment.CurrentOffset + 1;
                        }

                        if (remaining <= 0)
                        {
                            return;
                        }

                        var toRead = (int)Math.Min(buffer.Length, remaining);

                        using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        readTimeoutCts.CancelAfter(_options.ReadTimeout);

                        int bytesRead;
                        try
                        {
                            bytesRead = await stream.ReadAsync(buffer.AsMemory(0, toRead), readTimeoutCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            throw new TimeoutException($"Segment {segment.Id} stalled waiting for data.");
                        }

                        if (bytesRead == 0)
                        {
                            bool done;
                            lock (_segmentLock)
                            {
                                done = segment.CurrentOffset > segment.EndOffset;
                            }

                            if (done)
                            {
                                return;
                            }

                            throw new IOException($"Segment {segment.Id} stream ended prematurely before reaching EndOffset.");
                        }

                        await _rateLimiter.WaitAsync(bytesRead, ct).ConfigureAwait(false);

                        int bytesToWrite;
                        long writeOffset;
                        bool reachedEnd;

                        lock (_segmentLock)
                        {
                            var allowed = segment.EndOffset - segment.CurrentOffset + 1;
                            if (allowed <= 0)
                            {
                                return;
                            }

                            bytesToWrite = (int)Math.Min(bytesRead, allowed);
                            writeOffset = segment.CurrentOffset;
                            segment.ReservedEndOffset = writeOffset + bytesToWrite;
                            reachedEnd = (writeOffset + bytesToWrite) > segment.EndOffset;
                        }

                        await RandomAccess.WriteAsync(
                            fileHandle,
                            buffer.AsMemory(0, bytesToWrite),
                            writeOffset,
                            ct).ConfigureAwait(false);

                        lock (_segmentLock)
                        {
                            segment.CurrentOffset = writeOffset + bytesToWrite;
                            segment.ReservedEndOffset = segment.CurrentOffset;
                        }

                        Interlocked.Add(ref _bytesDownloaded, bytesToWrite);
                        _speedMeter.RecordBytes(bytesToWrite);

                        // Reset retry counter after making forward progress.
                        attempt = 0;

                        if (reachedEnd)
                        {
                            return;
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (DownloadRestartRequiredException)
                {
                    throw;
                }
                catch (Exception ex) when (IsTransientException(ex, ct))
                {
                    attempt++;
                    if (attempt > _options.MaxRetriesPerSegment)
                    {
                        throw new IOException(
                            $"Segment {segment.Id} failed after {_options.MaxRetriesPerSegment} retries: {ex.Message}",
                            ex);
                    }

                    var delay = ComputeBackoffDelay(attempt, ex is TransientHttpException th ? th.RetryAfter : null);
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task RunSingleStreamDownloadAsync(CancellationToken ct)
    {
        if (_totalBytes is > 0)
        {
            EnsureDiskSpaceAvailable(_totalBytes.Value);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(_options.BufferSizeBytes);
        try
        {
            var attempt = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    Interlocked.Exchange(ref _bytesDownloaded, 0);

                    using var fileHandle = File.OpenHandle(
                        _tempFilePath,
                        FileMode.Create,
                        FileAccess.ReadWrite,
                        FileShare.Read,
                        FileOptions.Asynchronous | FileOptions.RandomAccess);

                    if (_totalBytes is > 0)
                    {
                        RandomAccess.SetLength(fileHandle, _totalBytes.Value);
                    }

                    using var request = ConduitHttpClientProvider.CreateRequest(HttpMethod.Get, _resolvedUrl, CustomHeaders);
                    using var headerTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    headerTimeoutCts.CancelAfter(_options.ReadTimeout);

                    using var response = await _httpClientProvider.Client
                        .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerTimeoutCts.Token)
                        .ConfigureAwait(false);

                    if (IsTransientStatus(response.StatusCode))
                    {
                        throw new TransientHttpException(
                            $"Server returned HTTP {(int)response.StatusCode}.",
                            GetRetryAfterDelay(response));
                    }

                    response.EnsureSuccessStatusCode();

                    if (!_totalBytes.HasValue && response.Content.Headers.ContentLength is > 0)
                    {
                        lock (_stateLock)
                        {
                            _totalBytes = response.Content.Headers.ContentLength;
                        }
                    }

                    await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

                    long offset = 0;
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();

                        using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        readTimeoutCts.CancelAfter(_options.ReadTimeout);

                        int bytesRead;
                        try
                        {
                            bytesRead = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), readTimeoutCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            throw new TimeoutException("Download stream stalled waiting for data.");
                        }

                        if (bytesRead == 0)
                        {
                            break;
                        }

                        await _rateLimiter.WaitAsync(bytesRead, ct).ConfigureAwait(false);

                        await RandomAccess.WriteAsync(
                            fileHandle,
                            buffer.AsMemory(0, bytesRead),
                            offset,
                            ct).ConfigureAwait(false);

                        offset += bytesRead;
                        Interlocked.Exchange(ref _bytesDownloaded, offset);
                        _speedMeter.RecordBytes(bytesRead);
                    }

                    if (_totalBytes.HasValue && offset < _totalBytes.Value)
                    {
                        throw new IOException($"Stream ended early at {offset} of {_totalBytes.Value} bytes.");
                    }

                    lock (_stateLock)
                    {
                        _totalBytes ??= offset;
                    }

                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (IsTransientException(ex, ct))
                {
                    attempt++;
                    if (attempt > _options.MaxRetriesPerSegment)
                    {
                        throw new IOException($"Download failed after {_options.MaxRetriesPerSegment} retries: {ex.Message}", ex);
                    }

                    var delay = ComputeBackoffDelay(attempt, ex is TransientHttpException th ? th.RetryAfter : null);
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private Task CompleteZeroByteFileAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var handle = File.OpenHandle(
            _tempFilePath,
            FileMode.Create,
            FileAccess.ReadWrite,
            FileShare.Read,
            FileOptions.Asynchronous);
        RandomAccess.SetLength(handle, 0);
        return Task.CompletedTask;
    }

    private void FinalizeCompletedFile()
    {
        var finalPath = FileNameSanitizer.GetUniqueFilePath(_destinationDirectory, _fileName, reserveConduitTemp: false);
        File.Move(_tempFilePath, finalPath, overwrite: false);
        AtomicFileWriter.TryDelete(_stateFilePath);

        lock (_stateLock)
        {
            _finalFilePath = finalPath;
            _fileName = Path.GetFileName(finalPath);
            _completedAt = DateTimeOffset.UtcNow;
            _errorMessage = null;
            _requiresRestart = false;
            _speedMeter.Reset();
            _state = DownloadState.Completed;
        }
    }

    private void VerifySegmentsComplete(long expectedTotalBytes)
    {
        lock (_segmentLock)
        {
            long sum = 0;
            foreach (var seg in _segments)
            {
                if (seg.CurrentOffset != seg.EndOffset + 1)
                {
                    throw new IOException(
                        $"Segment {seg.Id} incomplete: expected offset {seg.EndOffset + 1}, actual {seg.CurrentOffset}.");
                }

                sum += seg.EndOffset - seg.StartOffset + 1;
            }

            if (sum != expectedTotalBytes)
            {
                throw new IOException($"Segment coverage mismatch: expected {expectedTotalBytes} bytes, got {sum}.");
            }
        }
    }

    private async Task RunCheckpointLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.CheckpointInterval);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            await SaveStateCheckpointAsync().ConfigureAwait(false);
        }
    }

    private async Task SaveStateCheckpointAsync()
    {
        if (!_hasInitializedTempFile || !_supportsRanges)
        {
            return;
        }

        List<PersistedSegment> segments;
        lock (_segmentLock)
        {
            if (_segments.Count == 0)
            {
                return;
            }

            segments = new List<PersistedSegment>(_segments.Count);
            foreach (var seg in _segments)
            {
                segments.Add(seg.ToPersisted());
            }
        }

        DownloadStateFile stateFile;
        lock (_stateLock)
        {
            if (_state == DownloadState.Completed)
            {
                return;
            }

            stateFile = new DownloadStateFile
            {
                SchemaVersion = 1,
                Id = Id,
                Url = Url,
                ResolvedUrl = _resolvedUrl,
                FileName = _fileName,
                DestinationDirectory = _destinationDirectory,
                TempFilePath = _tempFilePath,
                TotalBytes = _totalBytes,
                SupportsRanges = _supportsRanges,
                ETag = _eTag,
                LastModified = _lastModified,
                ConnectionCount = _connectionCount,
                CustomHeaders = CustomHeaders,
                CreatedAt = CreatedAt,
                Segments = segments
            };
        }

        try
        {
            await AtomicFileWriter.WriteJsonAtomicAsync(_stateFilePath, stateFile, ConduitJsonContext.Default.DownloadStateFile, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort checkpoint; next tick or shutdown will retry.
        }
    }

    private void EnsureDiskSpaceAvailable(long requiredTotalBytes)
    {
        var fullPath = Path.GetFullPath(_tempFilePath);
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
        {
            return;
        }

        try
        {
            var drive = new DriveInfo(root);
            long existingBytes = File.Exists(_tempFilePath) ? new FileInfo(_tempFilePath).Length : 0;
            var additionalNeeded = Math.Max(0, requiredTotalBytes - existingBytes);
            if (drive.AvailableFreeSpace < additionalNeeded)
            {
                throw new IOException(
                    $"Insufficient free disk space on {drive.Name}. Needed {additionalNeeded:N0} bytes, available {drive.AvailableFreeSpace:N0} bytes.");
            }
        }
        catch (ArgumentException)
        {
            // UNC paths do not map to a local DriveInfo; skip check gracefully.
        }
    }

    private bool HasSegments()
    {
        lock (_segmentLock)
        {
            return _segments.Count > 0;
        }
    }

    private void SetState(DownloadState newState)
    {
        lock (_stateLock)
        {
            _state = newState;
        }
    }

    private TimeSpan ComputeBackoffDelay(int attempt, TimeSpan? retryAfter)
    {
        if (retryAfter.HasValue && retryAfter.Value > TimeSpan.Zero)
        {
            return retryAfter.Value <= _options.MaxRetryDelay ? retryAfter.Value : _options.MaxRetryDelay;
        }

        var exponentialMs = _options.BaseRetryDelay.TotalMilliseconds * Math.Pow(2, attempt - 1);
        var cappedMs = Math.Min(exponentialMs, _options.MaxRetryDelay.TotalMilliseconds);
        var jitterFactor = 0.75 + (Random.Shared.NextDouble() * 0.5);
        return TimeSpan.FromMilliseconds(cappedMs * jitterFactor);
    }

    private static bool IsTransientStatus(HttpStatusCode statusCode) =>
        (int)statusCode >= 500 || statusCode == HttpStatusCode.TooManyRequests;

    private static bool IsTransientException(Exception ex, CancellationToken userCt) =>
        ex is TransientHttpException
            or HttpRequestException
            or IOException
            or TimeoutException
        || (ex is TaskCanceledException && !userCt.IsCancellationRequested);

    private static TimeSpan? GetRetryAfterDelay(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter is null)
        {
            return null;
        }

        if (retryAfter.Delta.HasValue)
        {
            return retryAfter.Delta.Value;
        }

        if (retryAfter.Date.HasValue)
        {
            var delta = retryAfter.Date.Value - DateTimeOffset.UtcNow;
            return delta > TimeSpan.Zero ? delta : null;
        }

        return null;
    }

    private sealed class TransientHttpException(string message, TimeSpan? retryAfter) : Exception(message)
    {
        public TimeSpan? RetryAfter { get; } = retryAfter;
    }
}
