namespace Conduit.Core.Models;

public sealed class ConduitSettings
{
    public string DefaultDownloadDirectory { get; set; } = GetDefaultDownloadsFolder();
    public int DefaultConnectionsPerDownload { get; set; } = 8;
    public int MaxConcurrentDownloads { get; set; } = 3;
    public bool IsSpeedLimitEnabled { get; set; }
    public long SpeedLimitBytesPerSecond { get; set; } = 10L * 1024 * 1024;
    public bool MonitorClipboard { get; set; }
    public string AppTheme { get; set; } = "System";
    public int WindowWidth { get; set; } = 1120;
    public int WindowHeight { get; set; } = 740;
    public int? WindowX { get; set; }
    public int? WindowY { get; set; }

    // BitTorrent settings
    public bool EnableDht { get; set; } = true;
    public bool SeedCompletedTorrents { get; set; }
    public long MaxUploadSpeedBytesPerSecond { get; set; }
    public int TorrentListenPort { get; set; }

    public static string GetDefaultDownloadsFolder()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = Path.Combine(userProfile, "Downloads");
        return Directory.Exists(downloads) ? downloads : userProfile;
    }

    public ConduitSettings Clone() => new()
    {
        DefaultDownloadDirectory = DefaultDownloadDirectory,
        DefaultConnectionsPerDownload = Math.Clamp(DefaultConnectionsPerDownload, 1, 16),
        MaxConcurrentDownloads = Math.Clamp(MaxConcurrentDownloads, 1, 10),
        IsSpeedLimitEnabled = IsSpeedLimitEnabled,
        SpeedLimitBytesPerSecond = Math.Max(64L * 1024, SpeedLimitBytesPerSecond),
        MonitorClipboard = MonitorClipboard,
        AppTheme = AppTheme is "Light" or "Dark" or "System" ? AppTheme : "System",
        WindowWidth = Math.Max(640, WindowWidth),
        WindowHeight = Math.Max(480, WindowHeight),
        WindowX = WindowX,
        WindowY = WindowY,
        EnableDht = EnableDht,
        SeedCompletedTorrents = SeedCompletedTorrents,
        MaxUploadSpeedBytesPerSecond = Math.Max(0, MaxUploadSpeedBytesPerSecond),
        TorrentListenPort = Math.Clamp(TorrentListenPort, 0, 65535)
    };
}
