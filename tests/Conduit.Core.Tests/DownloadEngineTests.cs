using System.Diagnostics;
using System.Security.Cryptography;
using Conduit.Core.Engine;
using Conduit.Core.Models;
using Conduit.Core.Utilities;
using Xunit.Abstractions;

namespace Conduit.Core.Tests;

public sealed class DownloadEngineTests(ITestOutputHelper output)
{
    private static DownloadEngineOptions FastTestOptions => new()
    {
        BaseRetryDelay = TimeSpan.FromMilliseconds(40),
        MaxRetryDelay = TimeSpan.FromMilliseconds(250),
        CheckpointInterval = TimeSpan.FromMilliseconds(150),
        ReadTimeout = TimeSpan.FromSeconds(10)
    };

    [Fact]
    public async Task MultiSegmentIntegrity_16Mb_8Connections_MatchesSha256()
    {
        await using var server = await KestrelDownloadTestServer.StartAsync(16 * 1024 * 1024);
        using var tempDir = new TempTestDirectory();
        await using var manager = new DownloadManager(tempDir.DataDir, FastTestOptions);
        await manager.InitializeAsync();

        var sw = Stopwatch.StartNew();
        var initial = await manager.EnqueueAsync(new DownloadRequest
        {
            Url = $"{server.BaseUrl}/fast.bin",
            DestinationDirectory = tempDir.DownloadsDir,
            ConnectionCount = 8
        });

        var completed = await manager.WaitForCompletionAsync(initial.Id);
        sw.Stop();

        Assert.Equal(DownloadState.Completed, completed.State);
        Assert.NotNull(completed.FinalFilePath);
        Assert.True(File.Exists(completed.FinalFilePath));
        Assert.Equal(server.Payload.Length, new FileInfo(completed.FinalFilePath!).Length);
        Assert.True(completed.Segments.Count >= 8, $"Expected at least 8 segments, got {completed.Segments.Count}");

        var actualHash = ComputeFileSha256(completed.FinalFilePath!);
        Assert.Equal(server.ExpectedSha256, actualHash);

        var mbPerSec = (server.Payload.Length / (1024.0 * 1024.0)) / Math.Max(0.001, sw.Elapsed.TotalSeconds);
        output.WriteLine($"16 MB 8-connection download completed in {sw.Elapsed.TotalMilliseconds:F1} ms ({mbPerSec:F1} MB/s). SHA-256={actualHash}");
    }

    [Fact]
    public async Task DynamicWorkStealing_ThrottledRange_StolenByFastWorkersAndMatchesSha256()
    {
        // Use 8 MB payload with 4 initial connections -> initial segments are 2 MB each.
        // Segment 0 ([0, 2MB-1]) starts in [0, 1MB), so the server throttles it heavily.
        // Once fast workers finish segments 1, 2, 3, they steal the upper half of segment 0 (>= 1MB),
        // which streams at full speed!
        await using var server = await KestrelDownloadTestServer.StartAsync(8 * 1024 * 1024);
        using var tempDir = new TempTestDirectory();
        await using var manager = new DownloadManager(tempDir.DataDir, FastTestOptions);
        await manager.InitializeAsync();

        var initial = await manager.EnqueueAsync(new DownloadRequest
        {
            Url = $"{server.BaseUrl}/steal.bin",
            DestinationDirectory = tempDir.DownloadsDir,
            ConnectionCount = 4
        });

        var completed = await manager.WaitForCompletionAsync(initial.Id);

        Assert.Equal(DownloadState.Completed, completed.State);
        Assert.NotNull(completed.FinalFilePath);
        Assert.True(
            completed.Segments.Count > 4,
            $"Expected dynamic work-stealing to split slow segment (> 4 total segments), actual: {completed.Segments.Count}");

        var actualHash = ComputeFileSha256(completed.FinalFilePath!);
        Assert.Equal(server.ExpectedSha256, actualHash);
        output.WriteLine($"Dynamic work-stealing created {completed.Segments.Count} total segments (initial 4) and verified SHA-256={actualHash}");
    }

    [Fact]
    public async Task PausePersistAndResume_AcrossEngineRestart_MatchesSha256()
    {
        await using var server = await KestrelDownloadTestServer.StartAsync(8 * 1024 * 1024);
        using var tempDir = new TempTestDirectory();

        Guid downloadId;
        long bytesAtPause;
        string statePath;

        await using (var manager1 = new DownloadManager(tempDir.DataDir, FastTestOptions))
        {
            await manager1.InitializeAsync();
            var created = await manager1.EnqueueAsync(new DownloadRequest
            {
                Url = $"{server.BaseUrl}/pausable.bin",
                DestinationDirectory = tempDir.DownloadsDir,
                ConnectionCount = 4
            });
            downloadId = created.Id;

            // Wait until at least 1.5 MB has been downloaded, then pause cleanly.
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                var snap = manager1.GetSnapshot(downloadId)!;
                if (snap.BytesDownloaded >= 1_500_000 || snap.State == DownloadState.Completed)
                {
                    break;
                }

                await Task.Delay(30);
            }

            await manager1.PauseAsync(downloadId);
            var pausedSnap = manager1.GetSnapshot(downloadId)!;

            Assert.Equal(DownloadState.Paused, pausedSnap.State);
            Assert.True(pausedSnap.BytesDownloaded > 0, "Expected non-zero progress before pause.");
            Assert.True(pausedSnap.BytesDownloaded < server.Payload.Length, "Expected pause before full completion.");
            bytesAtPause = pausedSnap.BytesDownloaded;
            statePath = pausedSnap.TempFilePath + ".state";
            Assert.True(File.Exists(statePath), "Expected .conduit.state checkpoint sidecar on disk.");
        }

        // Spin up a brand new DownloadManager instance from persisted disk catalog & sidecar state.
        await using var manager2 = new DownloadManager(tempDir.DataDir, FastTestOptions);
        await manager2.InitializeAsync();

        var restored = manager2.GetSnapshot(downloadId);
        Assert.NotNull(restored);
        Assert.Equal(DownloadState.Paused, restored!.State);
        Assert.True(restored.BytesDownloaded >= bytesAtPause - (512 * 1024));

        await manager2.ResumeAsync(downloadId);
        var completed = await manager2.WaitForCompletionAsync(downloadId);

        Assert.Equal(DownloadState.Completed, completed.State);
        Assert.NotNull(completed.FinalFilePath);
        Assert.False(File.Exists(statePath), "State sidecar should be cleaned up on completion.");

        var actualHash = ComputeFileSha256(completed.FinalFilePath!);
        Assert.Equal(server.ExpectedSha256, actualHash);
        output.WriteLine($"Paused at {bytesAtPause:N0} bytes, restored across engine disposal, resumed to completion. SHA-256={actualHash}");
    }

    [Fact]
    public async Task NonRangeServerFallback_WithoutContentLength_MatchesSha256()
    {
        await using var server = await KestrelDownloadTestServer.StartAsync(4 * 1024 * 1024);
        using var tempDir = new TempTestDirectory();
        await using var manager = new DownloadManager(tempDir.DataDir, FastTestOptions);
        await manager.InitializeAsync();

        var initial = await manager.EnqueueAsync(new DownloadRequest
        {
            Url = $"{server.BaseUrl}/no-range-chunked.bin",
            DestinationDirectory = tempDir.DownloadsDir,
            ConnectionCount = 8
        });

        var completed = await manager.WaitForCompletionAsync(initial.Id);

        Assert.Equal(DownloadState.Completed, completed.State);
        Assert.False(completed.SupportsRanges);
        Assert.NotNull(completed.FinalFilePath);
        Assert.Equal(server.Payload.Length, completed.BytesDownloaded);

        var actualHash = ComputeFileSha256(completed.FinalFilePath!);
        Assert.Equal(server.ExpectedSha256, actualHash);
        output.WriteLine($"Chunked non-range fallback completed ({completed.BytesDownloaded:N0} bytes). SHA-256={actualHash}");
    }

    [Fact]
    public async Task TransientFailureRecovery_Http503AndMidStreamDrop_RetriesAndMatchesSha256()
    {
        await using var server = await KestrelDownloadTestServer.StartAsync(8 * 1024 * 1024);
        using var tempDir = new TempTestDirectory();
        await using var manager = new DownloadManager(tempDir.DataDir, FastTestOptions);
        await manager.InitializeAsync();

        var initial = await manager.EnqueueAsync(new DownloadRequest
        {
            Url = $"{server.BaseUrl}/flaky.bin",
            DestinationDirectory = tempDir.DownloadsDir,
            ConnectionCount = 4
        });

        var completed = await manager.WaitForCompletionAsync(initial.Id);

        Assert.Equal(DownloadState.Completed, completed.State);
        Assert.NotNull(completed.FinalFilePath);

        var actualHash = ComputeFileSha256(completed.FinalFilePath!);
        Assert.Equal(server.ExpectedSha256, actualHash);
        output.WriteLine($"Recovered from 2x HTTP 503 + mid-stream socket abort. SHA-256={actualHash}");
    }

    [Fact]
    public async Task ETagMismatchOnResume_FlagsRestartRequired_AndRestartSucceeds()
    {
        await using var server = await KestrelDownloadTestServer.StartAsync(6 * 1024 * 1024);
        using var tempDir = new TempTestDirectory();
        await using var manager = new DownloadManager(tempDir.DataDir, FastTestOptions);
        await manager.InitializeAsync();

        var created = await manager.EnqueueAsync(new DownloadRequest
        {
            Url = $"{server.BaseUrl}/pausable.bin",
            DestinationDirectory = tempDir.DownloadsDir,
            ConnectionCount = 4
        });

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (manager.GetSnapshot(created.Id)!.BytesDownloaded >= 500_000)
            {
                break;
            }

            await Task.Delay(25);
        }

        await manager.PauseAsync(created.Id);

        // Mutate remote resource & ETag before resuming.
        var newPayload = new byte[6 * 1024 * 1024];
        new Random(99_999).NextBytes(newPayload);
        var newHash = Convert.ToHexString(SHA256.HashData(newPayload));
        server.UpdateMutablePayload(newPayload, "\"conduit-v2-changed\"");

        await manager.ResumeAsync(created.Id);
        var failed = await manager.WaitForCompletionAsync(created.Id);

        Assert.Equal(DownloadState.Failed, failed.State);
        Assert.True(failed.RequiresRestart, "ETag mismatch should surface RequiresRestart instead of corrupting the file.");

        // Restart cleanly from scratch and verify the new payload matches.
        await manager.RestartAsync(created.Id);
        var restarted = await manager.WaitForCompletionAsync(created.Id);

        Assert.Equal(DownloadState.Completed, restarted.State);
        Assert.Equal(newHash, ComputeFileSha256(restarted.FinalFilePath!));
    }

    [Fact]
    public async Task ProbeFallbackOnHead405_ResolvesUtf8FilenameStar_AndDeduplicatesCollisions()
    {
        await using var server = await KestrelDownloadTestServer.StartAsync(4 * 1024 * 1024);
        using var tempDir = new TempTestDirectory();
        await using var manager = new DownloadManager(tempDir.DataDir, FastTestOptions);
        await manager.InitializeAsync();

        var probe = await manager.ProbeAsync($"{server.BaseUrl}/head-405");
        Assert.Equal("conduit release v1.bin", probe.FileName);
        Assert.True(probe.SupportsRanges);
        Assert.Equal(2 * 1024 * 1024, probe.TotalBytes);

        var dl1 = await manager.EnqueueAsync(new DownloadRequest
        {
            Url = $"{server.BaseUrl}/head-405",
            DestinationDirectory = tempDir.DownloadsDir,
            PrefetchedProbe = probe
        });
        var c1 = await manager.WaitForCompletionAsync(dl1.Id);

        var dl2 = await manager.EnqueueAsync(new DownloadRequest
        {
            Url = $"{server.BaseUrl}/head-405",
            DestinationDirectory = tempDir.DownloadsDir,
            PrefetchedProbe = probe
        });
        var c2 = await manager.WaitForCompletionAsync(dl2.Id);

        Assert.Equal("conduit release v1.bin", c1.FileName);
        Assert.Equal("conduit release v1 (1).bin", c2.FileName);
    }

    [Fact]
    public async Task GlobalSpeedLimit_ThrottlesThroughput_AndMatchesSha256()
    {
        await using var server = await KestrelDownloadTestServer.StartAsync(2 * 1024 * 1024);
        using var tempDir = new TempTestDirectory();
        await using var manager = new DownloadManager(tempDir.DataDir, FastTestOptions);
        await manager.InitializeAsync();

        var settings = manager.Settings;
        settings.IsSpeedLimitEnabled = true;
        settings.SpeedLimitBytesPerSecond = 2 * 1024 * 1024; // 2 MB/s cap for 2 MB payload -> >= ~500 ms (after initial burst)
        await manager.UpdateSettingsAsync(settings);

        var sw = Stopwatch.StartNew();
        var initial = await manager.EnqueueAsync(new DownloadRequest
        {
            Url = $"{server.BaseUrl}/fast.bin",
            DestinationDirectory = tempDir.DownloadsDir,
            ConnectionCount = 4
        });

        var completed = await manager.WaitForCompletionAsync(initial.Id);
        sw.Stop();

        Assert.Equal(DownloadState.Completed, completed.State);
        Assert.Equal(server.ExpectedSha256, ComputeFileSha256(completed.FinalFilePath!));
        Assert.True(
            sw.ElapsedMilliseconds is >= 500 and < 3000,
            $"Expected rate limiter to throttle 2 MB payload near 0.75-1.0 s, actual: {sw.ElapsedMilliseconds} ms");
        output.WriteLine($"2 MB download with 2 MB/s global cap took {sw.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public void FileNameSanitizer_StripsTraversalAndReservedWindowsNames()
    {
        Assert.Equal("evil.exe", FileNameSanitizer.Sanitize("../../Windows/System32/evil.exe"));
        Assert.Equal("_CON.txt", FileNameSanitizer.Sanitize("CON.txt"));
        Assert.Equal("_nul", FileNameSanitizer.Sanitize("nul"));
        Assert.Equal("a_b_c.zip", FileNameSanitizer.Sanitize("a:b?c.zip"));
        Assert.Equal("download.bin", FileNameSanitizer.Sanitize("   ...   "));
    }

    private static string ComputeFileSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    private sealed class TempTestDirectory : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ConduitTests", Guid.NewGuid().ToString("N"));
        public string DataDir { get; }
        public string DownloadsDir { get; }

        public TempTestDirectory()
        {
            DataDir = Path.Combine(Root, "data");
            DownloadsDir = Path.Combine(Root, "downloads");
            Directory.CreateDirectory(DataDir);
            Directory.CreateDirectory(DownloadsDir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
