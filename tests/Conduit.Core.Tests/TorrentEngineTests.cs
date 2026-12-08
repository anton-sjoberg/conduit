using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Conduit.Core.Engine;
using Conduit.Core.Models;
using MonoTorrent;
using MonoTorrent.Client;
using Xunit.Abstractions;

namespace Conduit.Core.Tests;

public sealed class TorrentEngineTests(ITestOutputHelper output)
{
    private static DownloadEngineOptions LoopbackTorrentOptions => new()
    {
        EnableTorrentPortForwarding = false,
        EnableTorrentLocalPeerDiscovery = false,
        EnableTorrentDht = false,
        TorrentBindAddress = IPAddress.Loopback,
        UsePartialTorrentFiles = true
    };

    [Fact]
    public async Task TorrentFileDownload_LocalSeeder_MatchesSha256()
    {
        using var tempDir = new TempTorrentDirectory();
        var (torrentPath, expectedSha256, fileSize) = await CreateDeterministicTorrentAsync(
            tempDir.SeederDir,
            tempDir.Root,
            "conduit-torrent-sample.bin",
            sizeBytes: 3 * 1024 * 1024);

        await using var seeder = await LocalTorrentSeeder.StartAsync(torrentPath, tempDir.SeederDir, tempDir.SeederCacheDir);
        await using var manager = new DownloadManager(tempDir.DataDir, LoopbackTorrentOptions);
        await manager.InitializeAsync();

        var probe = await manager.ProbeTorrentFileAsync(torrentPath);
        Assert.False(probe.IsMagnetOnly);
        Assert.Equal("conduit-torrent-sample.bin", probe.Name);
        Assert.Equal(fileSize, probe.TotalBytes);
        Assert.Equal(1, probe.FileCount);

        var created = await manager.EnqueueAsync(new DownloadRequest
        {
            TorrentFilePath = torrentPath,
            DestinationDirectory = tempDir.DownloadsDir
        });

        Assert.Equal(DownloadKind.Torrent, created.Kind);
        Assert.NotNull(created.InfoHash);

        await WaitAndInjectPeerAsync(manager, created.InfoHash!, seeder.PeerUri);

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var completed = await manager.WaitForCompletionAsync(created.Id, timeoutCts.Token);

        Assert.Equal(DownloadState.Completed, completed.State);
        Assert.Equal(DownloadKind.Torrent, completed.Kind);
        Assert.NotNull(completed.FinalFilePath);
        Assert.True(File.Exists(completed.FinalFilePath), $"Expected completed file at {completed.FinalFilePath}");
        Assert.Equal(expectedSha256, ComputeFileSha256(completed.FinalFilePath!));

        output.WriteLine($"3 MB .torrent transfer verified via loopback seeder. SHA-256={expectedSha256}");
    }

    [Fact]
    public async Task MagnetLinkDownload_FetchesMetadataAndMatchesSha256()
    {
        using var tempDir = new TempTorrentDirectory();
        var (torrentPath, expectedSha256, _) = await CreateDeterministicTorrentAsync(
            tempDir.SeederDir,
            tempDir.Root,
            "conduit-magnet-sample.bin",
            sizeBytes: 2 * 1024 * 1024);

        var torrent = await Torrent.LoadAsync(torrentPath);
        var magnetUri = new MagnetLink(torrent.InfoHashes, "conduit-magnet-sample.bin").ToV1String();

        await using var seeder = await LocalTorrentSeeder.StartAsync(torrentPath, tempDir.SeederDir, tempDir.SeederCacheDir);
        await using var manager = new DownloadManager(tempDir.DataDir, LoopbackTorrentOptions);
        await manager.InitializeAsync();

        var probe = manager.ProbeMagnetLink(magnetUri);
        Assert.True(probe.IsMagnetOnly);
        Assert.Equal("conduit-magnet-sample.bin", probe.Name);

        var created = await manager.EnqueueAsync(new DownloadRequest
        {
            Url = magnetUri,
            DestinationDirectory = tempDir.DownloadsDir,
            PrefetchedTorrentProbe = probe
        });

        Assert.Equal(DownloadKind.Torrent, created.Kind);
        await WaitAndInjectPeerAsync(manager, probe.InfoHash, seeder.PeerUri);

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var completed = await manager.WaitForCompletionAsync(created.Id, timeoutCts.Token);

        Assert.Equal(DownloadState.Completed, completed.State);
        Assert.NotNull(completed.FinalFilePath);
        Assert.True(File.Exists(completed.FinalFilePath));
        Assert.Equal(expectedSha256, ComputeFileSha256(completed.FinalFilePath!));

        output.WriteLine($"2 MB magnet metadata + transfer verified via loopback seeder. SHA-256={expectedSha256}");
    }

    [Fact]
    public async Task TorrentPausePersistAndResume_SurvivesOriginalTorrentDeletion_AndMatchesSha256()
    {
        using var tempDir = new TempTorrentDirectory();
        var (torrentPath, expectedSha256, _) = await CreateDeterministicTorrentAsync(
            tempDir.SeederDir,
            tempDir.Root,
            "conduit-resume-sample.bin",
            sizeBytes: 3 * 1024 * 1024);

        // Throttle seeder upload rate to 1.5 MB/s so we can reliably pause mid-transfer.
        await using var seeder = await LocalTorrentSeeder.StartAsync(
            torrentPath,
            tempDir.SeederDir,
            tempDir.SeederCacheDir,
            maxUploadRateBytesPerSecond: 1_500_000);

        Guid downloadId;
        string infoHash;

        await using (var manager1 = new DownloadManager(tempDir.DataDir, LoopbackTorrentOptions))
        {
            await manager1.InitializeAsync();
            var created = await manager1.EnqueueAsync(new DownloadRequest
            {
                TorrentFilePath = torrentPath,
                DestinationDirectory = tempDir.DownloadsDir
            });
            downloadId = created.Id;
            infoHash = created.InfoHash!;

            // Delete the original .torrent file immediately to prove Conduit's internal cached copy works.
            File.Delete(torrentPath);

            await WaitAndInjectPeerAsync(manager1, infoHash, seeder.PeerUri);

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                var snap = manager1.GetSnapshot(downloadId)!;
                if (snap.BytesDownloaded >= 256 * 1024 || snap.State == DownloadState.Completed)
                {
                    break;
                }

                await Task.Delay(50);
            }

            await manager1.PauseAsync(downloadId);
            var paused = manager1.GetSnapshot(downloadId)!;
            Assert.Equal(DownloadState.Paused, paused.State);
            Assert.True(paused.BytesDownloaded > 0);
        }

        // Restore in a fresh DownloadManager instance and finish to completion.
        await using var manager2 = new DownloadManager(tempDir.DataDir, LoopbackTorrentOptions);
        await manager2.InitializeAsync();

        var restored = manager2.GetSnapshot(downloadId);
        Assert.NotNull(restored);
        Assert.Equal(DownloadKind.Torrent, restored!.Kind);
        Assert.Equal(DownloadState.Paused, restored.State);

        await manager2.ResumeAsync(downloadId);
        await WaitAndInjectPeerAsync(manager2, infoHash, seeder.PeerUri);

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var completed = await manager2.WaitForCompletionAsync(downloadId, timeoutCts.Token);

        Assert.Equal(DownloadState.Completed, completed.State);
        Assert.NotNull(completed.FinalFilePath);
        Assert.True(File.Exists(completed.FinalFilePath));
        Assert.Equal(expectedSha256, ComputeFileSha256(completed.FinalFilePath!));

        output.WriteLine($"Paused, restored across disposal after deleting original .torrent, resumed to completion. SHA-256={expectedSha256}");
    }

    private static async Task WaitAndInjectPeerAsync(DownloadManager manager, string infoHashHex, Uri peerUri)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (await manager.TryAddDirectTorrentPeerAsync(infoHashHex, peerUri))
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Timed out waiting for torrent {infoHashHex} to initialize in DownloadManager.");
    }

    private static async Task<(string TorrentPath, string ExpectedSha256, long FileSize)> CreateDeterministicTorrentAsync(
        string sourceDirectory,
        string torrentOutputDir,
        string fileName,
        int sizeBytes)
    {
        var payload = new byte[sizeBytes];
        new Random(77_2026).NextBytes(payload);

        var filePath = Path.Combine(sourceDirectory, fileName);
        await File.WriteAllBytesAsync(filePath, payload);
        var sha256 = Convert.ToHexString(SHA256.HashData(payload));

        var creator = new TorrentCreator
        {
            PieceLength = 128 * 1024,
            Private = false
        };
        creator.Announces.Add(["http://127.0.0.1:9/announce"]);

        var torrentPath = Path.Combine(torrentOutputDir, Path.ChangeExtension(fileName, ".torrent"));
        await creator.CreateAsync(new TorrentFileSource(filePath), torrentPath);

        return (torrentPath, sha256, sizeBytes);
    }

    private static string ComputeFileSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    private sealed class LocalTorrentSeeder : IAsyncDisposable
    {
        private readonly ClientEngine _engine;
        public Uri PeerUri { get; }

        private LocalTorrentSeeder(ClientEngine engine, Uri peerUri)
        {
            _engine = engine;
            PeerUri = peerUri;
        }

        public static async Task<LocalTorrentSeeder> StartAsync(
            string torrentPath,
            string seedDirectory,
            string cacheDirectory,
            int maxUploadRateBytesPerSecond = 0)
        {
            Directory.CreateDirectory(cacheDirectory);

            var freePort = GetFreeLoopbackPort();
            var engineSettings = new EngineSettingsBuilder
            {
                CacheDirectory = cacheDirectory,
                AllowPortForwarding = false,
                AllowLocalPeerDiscovery = false,
                AutoSaveLoadDhtCache = false,
                AutoSaveLoadFastResume = false,
                DhtEndPoint = null,
                ListenEndPoints = new Dictionary<string, IPEndPoint>
                {
                    ["ipv4"] = new IPEndPoint(IPAddress.Loopback, freePort)
                },
                MaximumUploadRate = maxUploadRateBytesPerSecond
            }.ToSettings();

            var engine = new ClientEngine(engineSettings);
            var torrent = await Torrent.LoadAsync(torrentPath);
            var torrentSettings = new TorrentSettingsBuilder
            {
                AllowDht = false,
                AllowPeerExchange = false,
                CreateContainingDirectory = false
            }.ToSettings();

            var manager = await engine.AddAsync(torrent, seedDirectory, torrentSettings);
            await manager.StartAsync();

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline && manager.State != TorrentState.Seeding)
            {
                await Task.Delay(50);
            }

            if (manager.State != TorrentState.Seeding)
            {
                await engine.StopAllAsync();
                engine.Dispose();
                throw new InvalidOperationException($"Local seeder failed to enter Seeding state (current: {manager.State}).");
            }

            var peerUri = new Uri($"ipv4://{IPAddress.Loopback}:{freePort}");
            return new LocalTorrentSeeder(engine, peerUri);
        }

        private static int GetFreeLoopbackPort()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        public async ValueTask DisposeAsync()
        {
            await _engine.StopAllAsync(TimeSpan.FromSeconds(3));
            _engine.Dispose();
        }
    }

    private sealed class TempTorrentDirectory : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ConduitTorrentTests", Guid.NewGuid().ToString("N"));
        public string DataDir { get; }
        public string DownloadsDir { get; }
        public string SeederDir { get; }
        public string SeederCacheDir { get; }

        public TempTorrentDirectory()
        {
            DataDir = Path.Combine(Root, "data");
            DownloadsDir = Path.Combine(Root, "downloads");
            SeederDir = Path.Combine(Root, "seeder");
            SeederCacheDir = Path.Combine(Root, "seeder-cache");
            Directory.CreateDirectory(DataDir);
            Directory.CreateDirectory(DownloadsDir);
            Directory.CreateDirectory(SeederDir);
            Directory.CreateDirectory(SeederCacheDir);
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
