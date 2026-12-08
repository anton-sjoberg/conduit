using CommunityToolkit.Mvvm.ComponentModel;
using Conduit.App.Services;
using Conduit.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Conduit.App.ViewModels;

public sealed partial class DownloadItemViewModel : ObservableObject
{
    private static readonly SolidColorBrush AccentBadgeBg = new(Color.FromArgb(32, 14, 165, 233));
    private static readonly SolidColorBrush AccentBadgeFg = new(Color.FromArgb(255, 14, 165, 233));
    private static readonly SolidColorBrush SuccessBadgeBg = new(Color.FromArgb(32, 16, 185, 129));
    private static readonly SolidColorBrush SuccessBadgeFg = new(Color.FromArgb(255, 16, 185, 129));
    private static readonly SolidColorBrush WarningBadgeBg = new(Color.FromArgb(36, 245, 158, 11));
    private static readonly SolidColorBrush WarningBadgeFg = new(Color.FromArgb(255, 217, 119, 6));
    private static readonly SolidColorBrush ErrorBadgeBg = new(Color.FromArgb(36, 239, 68, 68));
    private static readonly SolidColorBrush ErrorBadgeFg = new(Color.FromArgb(255, 239, 68, 68));
    private static readonly SolidColorBrush NeutralBadgeBg = new(Color.FromArgb(28, 128, 128, 128));
    private static readonly SolidColorBrush NeutralBadgeFg = new(Color.FromArgb(255, 148, 163, 184));

    public Guid Id { get; }

    [ObservableProperty]
    public partial DownloadKind Kind { get; set; }

    [ObservableProperty]
    public partial string FileName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FileGlyph { get; set; } = "\uE8A5";

    [ObservableProperty]
    public partial string Url { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SourceHost { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string DestinationDirectory { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? FinalFilePath { get; set; }

    [ObservableProperty]
    public partial DownloadState State { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial Brush StatusBadgeBackground { get; set; } = NeutralBadgeBg;

    [ObservableProperty]
    public partial Brush StatusBadgeForeground { get; set; } = NeutralBadgeFg;

    [ObservableProperty]
    public partial long BytesDownloaded { get; set; }

    [ObservableProperty]
    public partial long? TotalBytes { get; set; }

    [ObservableProperty]
    public partial double ProgressRatio { get; set; }

    [ObservableProperty]
    public partial string ProgressText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SizeText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SpeedText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string EtaText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ConnectionsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    public partial bool RequiresRestart { get; set; }

    [ObservableProperty]
    public partial bool IsIndeterminate { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<SegmentSnapshot> Segments { get; set; } = [];

    [ObservableProperty]
    public partial int SegmentVersion { get; set; }

    public Visibility SpeedVisibility => string.IsNullOrEmpty(SpeedText) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility EtaVisibility => string.IsNullOrEmpty(EtaText) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ConnectionsVisibility => string.IsNullOrEmpty(ConnectionsText) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ErrorVisibility => string.IsNullOrWhiteSpace(ErrorMessage) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ProgressBarVisibility => State == DownloadState.Completed ? Visibility.Collapsed : Visibility.Visible;

    public Visibility PauseVisibility =>
        State is DownloadState.Downloading or DownloadState.Probing or DownloadState.Queued
            ? Visibility.Visible
            : Visibility.Collapsed;

    public Visibility ResumeVisibility =>
        (State is DownloadState.Paused or DownloadState.Failed or DownloadState.Canceled) && !RequiresRestart
            ? Visibility.Visible
            : Visibility.Collapsed;

    public Visibility RestartVisibility =>
        RequiresRestart ? Visibility.Visible : Visibility.Collapsed;

    public Visibility CancelVisibility =>
        State is DownloadState.Downloading or DownloadState.Probing or DownloadState.Queued or DownloadState.Paused
            ? Visibility.Visible
            : Visibility.Collapsed;

    public Visibility CompletedActionsVisibility =>
        State == DownloadState.Completed ? Visibility.Visible : Visibility.Collapsed;

    public DownloadItemViewModel(DownloadSnapshot snapshot)
    {
        Id = snapshot.Id;
        ApplySnapshot(snapshot);
    }

    public void ApplySnapshot(DownloadSnapshot snapshot)
    {
        var previousState = State;
        var previousRestart = RequiresRestart;
        var previousError = ErrorMessage;
        var previousSpeed = SpeedText;
        var previousEta = EtaText;
        var previousConnections = ConnectionsText;

        Kind = snapshot.Kind;
        FileName = snapshot.FileName;
        FileGlyph = snapshot.Kind == DownloadKind.Torrent
            ? (snapshot.FileCount > 1 ? "\uE8B7" : (snapshot.TotalBytes.HasValue ? FormatHelper.GetFileIconGlyph(snapshot.FileName) : "\uE774"))
            : FormatHelper.GetFileIconGlyph(snapshot.FileName);
        Url = snapshot.Url;

        SourceHost = snapshot.Kind == DownloadKind.Torrent
            ? (snapshot.FileCount > 1
                ? $"BitTorrent · {snapshot.FileCount} files"
                : (snapshot.TotalBytes.HasValue ? "BitTorrent" : "BitTorrent · Magnet"))
            : FormatHelper.GetHostDisplay(snapshot.ResolvedUrl);

        DestinationDirectory = snapshot.DestinationDirectory;
        FinalFilePath = snapshot.FinalFilePath;
        State = snapshot.State;
        BytesDownloaded = snapshot.BytesDownloaded;
        TotalBytes = snapshot.TotalBytes;
        ProgressRatio = snapshot.ProgressRatio;
        RequiresRestart = snapshot.RequiresRestart;
        ErrorMessage = snapshot.ErrorMessage;
        IsIndeterminate = snapshot.State == DownloadState.Probing ||
                          (snapshot.State == DownloadState.Downloading && !snapshot.TotalBytes.HasValue);

        StatusText = snapshot.State switch
        {
            DownloadState.Queued => "Queued",
            DownloadState.Probing => snapshot.Kind == DownloadKind.Torrent ? "Fetching metadata" : "Connecting",
            DownloadState.Downloading => "Downloading",
            DownloadState.Paused => "Paused",
            DownloadState.Completed => "Completed",
            DownloadState.Failed => snapshot.RequiresRestart ? "Restart needed" : "Failed",
            DownloadState.Canceled => "Canceled",
            _ => snapshot.State.ToString()
        };

        (StatusBadgeBackground, StatusBadgeForeground) = snapshot.State switch
        {
            DownloadState.Downloading or DownloadState.Probing => (AccentBadgeBg, AccentBadgeFg),
            DownloadState.Completed => (SuccessBadgeBg, SuccessBadgeFg),
            DownloadState.Paused or DownloadState.Queued => (WarningBadgeBg, WarningBadgeFg),
            DownloadState.Failed => (ErrorBadgeBg, ErrorBadgeFg),
            _ => (NeutralBadgeBg, NeutralBadgeFg)
        };

        SizeText = snapshot.TotalBytes.HasValue
            ? snapshot.State == DownloadState.Completed
                ? FormatHelper.FormatBytes(snapshot.TotalBytes.Value)
                : $"{FormatHelper.FormatBytes(snapshot.BytesDownloaded)} / {FormatHelper.FormatBytes(snapshot.TotalBytes.Value)}"
            : (snapshot.Kind == DownloadKind.Torrent && snapshot.BytesDownloaded == 0
                ? "Waiting for peers..."
                : FormatHelper.FormatBytes(snapshot.BytesDownloaded));

        ProgressText = snapshot.TotalBytes.HasValue
            ? $"{snapshot.ProgressRatio * 100.0:F0}%"
            : (snapshot.State == DownloadState.Completed ? "100%" : string.Empty);

        SpeedText = snapshot.State == DownloadState.Downloading
            ? FormatHelper.FormatSpeed(snapshot.SpeedBytesPerSecond)
            : string.Empty;

        EtaText = snapshot.State == DownloadState.Downloading
            ? FormatHelper.FormatEta(snapshot.EstimatedTimeRemaining)
            : string.Empty;

        if (snapshot.Kind == DownloadKind.Torrent)
        {
            if (snapshot.State is DownloadState.Downloading or DownloadState.Probing)
            {
                var peersPart = snapshot.ConnectedSeeds > 0
                    ? $"{snapshot.ConnectedPeers} peers ({snapshot.ConnectedSeeds} seeds)"
                    : $"{snapshot.ConnectedPeers} peers";

                var upSpeed = FormatHelper.FormatSpeed(snapshot.UploadSpeedBytesPerSecond);
                ConnectionsText = string.IsNullOrEmpty(upSpeed) ? peersPart : $"{peersPart} · ↑ {upSpeed}";
            }
            else
            {
                ConnectionsText = string.Empty;
            }
        }
        else
        {
            ConnectionsText = snapshot.State == DownloadState.Downloading
                ? (snapshot.SupportsRanges
                    ? $"{Math.Max(1, snapshot.ActiveConnections)}/{snapshot.ConnectionCount} conns"
                    : "1 stream")
                : string.Empty;
        }

        Segments = snapshot.Segments;
        SegmentVersion++;

        if (previousState != State || previousRestart != RequiresRestart)
        {
            OnPropertyChanged(nameof(ProgressBarVisibility));
            OnPropertyChanged(nameof(PauseVisibility));
            OnPropertyChanged(nameof(ResumeVisibility));
            OnPropertyChanged(nameof(RestartVisibility));
            OnPropertyChanged(nameof(CancelVisibility));
            OnPropertyChanged(nameof(CompletedActionsVisibility));
        }

        if (previousSpeed != SpeedText)
        {
            OnPropertyChanged(nameof(SpeedVisibility));
        }

        if (previousEta != EtaText)
        {
            OnPropertyChanged(nameof(EtaVisibility));
        }

        if (previousConnections != ConnectionsText)
        {
            OnPropertyChanged(nameof(ConnectionsVisibility));
        }

        if (previousError != ErrorMessage)
        {
            OnPropertyChanged(nameof(ErrorVisibility));
        }
    }
}
