using CommunityToolkit.Mvvm.ComponentModel;
using Conduit.Core.Engine;
using Conduit.Core.Models;

namespace Conduit.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly DownloadManager _downloadManager;
    private bool _isLoading;

    public event Action<string>? ThemeChanged;

    [ObservableProperty]
    public partial string DefaultDownloadDirectory { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int DefaultConnectionsPerDownload { get; set; } = 8;

    [ObservableProperty]
    public partial double MaxConcurrentDownloads { get; set; } = 3;

    [ObservableProperty]
    public partial bool IsSpeedLimitEnabled { get; set; }

    [ObservableProperty]
    public partial double SpeedLimitMegabytesPerSecond { get; set; } = 10.0;

    [ObservableProperty]
    public partial bool MonitorClipboard { get; set; }

    [ObservableProperty]
    public partial int SelectedThemeIndex { get; set; }

    [ObservableProperty]
    public partial bool EnableDht { get; set; } = true;

    [ObservableProperty]
    public partial bool SeedCompletedTorrents { get; set; }

    [ObservableProperty]
    public partial double MaxUploadMegabytesPerSecond { get; set; }

    public IReadOnlyList<string> ThemeOptions { get; } = ["System", "Light", "Dark"];

    public SettingsViewModel(DownloadManager downloadManager)
    {
        _downloadManager = downloadManager;
        LoadFromManager();
    }

    public void LoadFromManager()
    {
        _isLoading = true;
        try
        {
            var s = _downloadManager.Settings;
            DefaultDownloadDirectory = s.DefaultDownloadDirectory;
            DefaultConnectionsPerDownload = Math.Clamp(s.DefaultConnectionsPerDownload, 1, 16);
            MaxConcurrentDownloads = Math.Clamp(s.MaxConcurrentDownloads, 1, 10);
            IsSpeedLimitEnabled = s.IsSpeedLimitEnabled;
            SpeedLimitMegabytesPerSecond = Math.Round(Math.Max(0.5, s.SpeedLimitBytesPerSecond / (1024.0 * 1024.0)), 1);
            MonitorClipboard = s.MonitorClipboard;
            SelectedThemeIndex = s.AppTheme switch
            {
                "Light" => 1,
                "Dark" => 2,
                _ => 0
            };
            EnableDht = s.EnableDht;
            SeedCompletedTorrents = s.SeedCompletedTorrents;
            MaxUploadMegabytesPerSecond = s.MaxUploadSpeedBytesPerSecond > 0
                ? Math.Round(s.MaxUploadSpeedBytesPerSecond / (1024.0 * 1024.0), 1)
                : 0.0;
        }
        finally
        {
            _isLoading = false;
        }
    }

    public async Task SaveAsync()
    {
        if (_isLoading)
        {
            return;
        }

        var current = _downloadManager.Settings;
        current.DefaultDownloadDirectory = string.IsNullOrWhiteSpace(DefaultDownloadDirectory)
            ? ConduitSettings.GetDefaultDownloadsFolder()
            : DefaultDownloadDirectory.Trim();
        current.DefaultConnectionsPerDownload = Math.Clamp(DefaultConnectionsPerDownload, 1, 16);
        current.MaxConcurrentDownloads = Math.Clamp((int)Math.Round(MaxConcurrentDownloads), 1, 10);
        current.IsSpeedLimitEnabled = IsSpeedLimitEnabled;
        var mbps = double.IsNaN(SpeedLimitMegabytesPerSecond) ? 10.0 : Math.Clamp(SpeedLimitMegabytesPerSecond, 0.1, 10_000.0);
        current.SpeedLimitBytesPerSecond = (long)(mbps * 1024.0 * 1024.0);
        current.MonitorClipboard = MonitorClipboard;
        current.AppTheme = SelectedThemeIndex switch
        {
            1 => "Light",
            2 => "Dark",
            _ => "System"
        };
        current.EnableDht = EnableDht;
        current.SeedCompletedTorrents = SeedCompletedTorrents;
        var upMbps = double.IsNaN(MaxUploadMegabytesPerSecond) ? 0.0 : Math.Clamp(MaxUploadMegabytesPerSecond, 0.0, 10_000.0);
        current.MaxUploadSpeedBytesPerSecond = upMbps > 0.0 ? (long)(upMbps * 1024.0 * 1024.0) : 0;

        await _downloadManager.UpdateSettingsAsync(current);
        ThemeChanged?.Invoke(current.AppTheme);
    }

    partial void OnDefaultDownloadDirectoryChanged(string value) => _ = SaveAsync();
    partial void OnDefaultConnectionsPerDownloadChanged(int value) => _ = SaveAsync();
    partial void OnMaxConcurrentDownloadsChanged(double value) => _ = SaveAsync();
    partial void OnIsSpeedLimitEnabledChanged(bool value) => _ = SaveAsync();
    partial void OnSpeedLimitMegabytesPerSecondChanged(double value) => _ = SaveAsync();
    partial void OnMonitorClipboardChanged(bool value) => _ = SaveAsync();
    partial void OnSelectedThemeIndexChanged(int value) => _ = SaveAsync();
    partial void OnEnableDhtChanged(bool value) => _ = SaveAsync();
    partial void OnSeedCompletedTorrentsChanged(bool value) => _ = SaveAsync();
    partial void OnMaxUploadMegabytesPerSecondChanged(double value) => _ = SaveAsync();
}
