using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Conduit.App.Services;
using Conduit.Core.Engine;
using Conduit.Core.Models;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Conduit.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly DownloadManager _downloadManager;
    private readonly ShellService _shellService;
    private readonly Dictionary<Guid, DownloadItemViewModel> _itemMap = [];
    private DispatcherQueue? _dispatcherQueue;
    private DispatcherQueueTimer? _uiTimer;
    private string? _lastDismissedClipboardUrl;

    public ObservableCollection<DownloadItemViewModel> VisibleDownloads { get; } = [];

    [ObservableProperty]
    public partial DownloadFilter ActiveFilter { get; set; } = DownloadFilter.All;

    [ObservableProperty]
    public partial string SearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int ActiveDownloadCount { get; set; }

    [ObservableProperty]
    public partial string AggregateSpeedText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PageTitle { get; set; } = "All Downloads";

    [ObservableProperty]
    public partial string SummarySubtitle { get; set; } = "0 items";

    [ObservableProperty]
    public partial bool IsClipboardBannerOpen { get; set; }

    [ObservableProperty]
    public partial string ClipboardBannerTitle { get; set; } = "URL detected in clipboard";

    [ObservableProperty]
    public partial string ClipboardDetectedUrl { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasAnyPausedOrFailed { get; set; }

    [ObservableProperty]
    public partial bool HasAnyActive { get; set; }

    [ObservableProperty]
    public partial bool HasAnyCompleted { get; set; }

    public Visibility ActiveBadgeVisibility => ActiveDownloadCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility AggregateSpeedVisibility => string.IsNullOrEmpty(AggregateSpeedText) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility EmptyStateVisibility => VisibleDownloads.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public string EmptyStateTitle => ActiveFilter switch
    {
        DownloadFilter.Active => "No active downloads",
        DownloadFilter.Completed => "No completed downloads",
        _ => string.IsNullOrWhiteSpace(SearchQuery) ? "No downloads yet" : "No matching downloads"
    };

    public string EmptyStateSubtitle => ActiveFilter switch
    {
        DownloadFilter.Active => "Add a URL or resume a paused transfer to get started.",
        DownloadFilter.Completed => "Finished downloads will appear here with quick file actions.",
        _ => string.IsNullOrWhiteSpace(SearchQuery)
            ? "Click Add Download (Ctrl+N) or drag and drop a link or .torrent file anywhere in this window."
            : $"No downloads match \"{SearchQuery}\"."
    };

    public MainViewModel(DownloadManager downloadManager, ShellService shellService)
    {
        _downloadManager = downloadManager;
        _shellService = shellService;
        _downloadManager.CatalogChanged += OnCatalogChanged;
    }

    public DownloadManager Manager => _downloadManager;
    public ShellService Shell => _shellService;

    public void AttachDispatcher(DispatcherQueue dispatcherQueue)
    {
        if (_uiTimer is not null)
        {
            return;
        }

        _dispatcherQueue = dispatcherQueue;
        _uiTimer = dispatcherQueue.CreateTimer();
        _uiTimer.Interval = TimeSpan.FromMilliseconds(200);
        _uiTimer.IsRepeating = true;
        _uiTimer.Tick += (_, _) => RefreshSnapshotsOnUiThread();
        _uiTimer.Start();

        RefreshSnapshotsOnUiThread();
    }

    public void StopTimer()
    {
        _uiTimer?.Stop();
    }

    partial void OnActiveFilterChanged(DownloadFilter value)
    {
        PageTitle = value switch
        {
            DownloadFilter.Active => "Active Downloads",
            DownloadFilter.Completed => "Completed Downloads",
            _ => "All Downloads"
        };

        RefreshSnapshotsOnUiThread();
        NotifyEmptyState();
    }

    partial void OnSearchQueryChanged(string value)
    {
        RefreshSnapshotsOnUiThread();
        NotifyEmptyState();
    }

    partial void OnActiveDownloadCountChanged(int value)
    {
        OnPropertyChanged(nameof(ActiveBadgeVisibility));
    }

    partial void OnAggregateSpeedTextChanged(string value)
    {
        OnPropertyChanged(nameof(AggregateSpeedVisibility));
    }

    public async Task CheckClipboardForUrlAsync()
    {
        if (!_downloadManager.Settings.MonitorClipboard)
        {
            return;
        }

        var url = await _shellService.TryGetClipboardDownloadTargetAsync();
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        if (string.Equals(url, _lastDismissedClipboardUrl, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(url, ClipboardDetectedUrl, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var snapshots = _downloadManager.GetSnapshots();
        if (snapshots.Any(s => string.Equals(s.Url, url, StringComparison.OrdinalIgnoreCase) &&
                               s.State is DownloadState.Downloading or DownloadState.Queued or DownloadState.Probing))
        {
            return;
        }

        ClipboardBannerTitle = FormatHelper.IsMagnetUri(url)
            ? "Magnet link detected in clipboard"
            : "URL detected in clipboard";
        ClipboardDetectedUrl = url;
        IsClipboardBannerOpen = true;
    }

    public void DismissClipboardBanner()
    {
        _lastDismissedClipboardUrl = ClipboardDetectedUrl;
        IsClipboardBannerOpen = false;
    }

    [RelayCommand]
    private async Task PauseAllAsync() => await _downloadManager.PauseAllAsync();

    [RelayCommand]
    private async Task ResumeAllAsync() => await _downloadManager.ResumeAllAsync();

    [RelayCommand]
    private async Task ClearCompletedAsync() => await _downloadManager.ClearCompletedAsync();

    public Task PauseItemAsync(Guid id) => _downloadManager.PauseAsync(id);
    public Task ResumeItemAsync(Guid id) => _downloadManager.ResumeAsync(id);
    public Task RestartItemAsync(Guid id) => _downloadManager.RestartAsync(id);
    public Task CancelItemAsync(Guid id) => _downloadManager.CancelAsync(id);
    public Task RemoveItemAsync(Guid id) => _downloadManager.RemoveAsync(id, deleteFileFromDisk: false);

    private void OnCatalogChanged()
    {
        _dispatcherQueue?.TryEnqueue(RefreshSnapshotsOnUiThread);
    }

    public void RefreshSnapshotsOnUiThread()
    {
        var snapshots = _downloadManager.GetSnapshots();

        var activeCount = 0;
        var pausedOrFailedCount = 0;
        var completedCount = 0;
        double aggregateSpeed = 0;

        var liveIds = new HashSet<Guid>(snapshots.Count);
        var desiredOrder = new List<DownloadItemViewModel>(snapshots.Count);

        foreach (var snap in snapshots)
        {
            liveIds.Add(snap.Id);

            if (snap.State is DownloadState.Downloading or DownloadState.Probing or DownloadState.Queued)
            {
                activeCount++;
                aggregateSpeed += snap.SpeedBytesPerSecond;
            }
            else if (snap.State is DownloadState.Paused or DownloadState.Failed)
            {
                pausedOrFailedCount++;
            }
            else if (snap.State is DownloadState.Completed or DownloadState.Canceled)
            {
                completedCount++;
            }

            if (!_itemMap.TryGetValue(snap.Id, out var vm))
            {
                vm = new DownloadItemViewModel(snap);
                _itemMap[snap.Id] = vm;
            }
            else
            {
                vm.ApplySnapshot(snap);
            }

            if (MatchesFilterAndSearch(snap))
            {
                desiredOrder.Add(vm);
            }
        }

        if (_itemMap.Count != liveIds.Count)
        {
            var staleIds = _itemMap.Keys.Where(id => !liveIds.Contains(id)).ToList();
            foreach (var staleId in staleIds)
            {
                _itemMap.Remove(staleId);
            }
        }

        var desiredSet = new HashSet<DownloadItemViewModel>(desiredOrder);
        for (var i = VisibleDownloads.Count - 1; i >= 0; i--)
        {
            if (!desiredSet.Contains(VisibleDownloads[i]))
            {
                VisibleDownloads.RemoveAt(i);
            }
        }

        for (var targetIndex = 0; targetIndex < desiredOrder.Count; targetIndex++)
        {
            var item = desiredOrder[targetIndex];
            if (targetIndex < VisibleDownloads.Count && ReferenceEquals(VisibleDownloads[targetIndex], item))
            {
                continue;
            }

            var currentIndex = VisibleDownloads.IndexOf(item);
            if (currentIndex >= 0)
            {
                VisibleDownloads.Move(currentIndex, targetIndex);
            }
            else
            {
                VisibleDownloads.Insert(targetIndex, item);
            }
        }

        ActiveDownloadCount = activeCount;
        HasAnyActive = activeCount > 0;
        HasAnyPausedOrFailed = pausedOrFailedCount > 0;
        HasAnyCompleted = completedCount > 0;
        AggregateSpeedText = aggregateSpeed > 1.0 ? FormatHelper.FormatSpeed(aggregateSpeed) : string.Empty;

        var totalVisible = VisibleDownloads.Count;
        SummarySubtitle = totalVisible == 1 ? "1 item" : $"{totalVisible} items";

        NotifyEmptyState();
    }

    private bool MatchesFilterAndSearch(DownloadSnapshot snap)
    {
        var filterMatch = ActiveFilter switch
        {
            DownloadFilter.Active => snap.State is DownloadState.Downloading or DownloadState.Probing or DownloadState.Queued or DownloadState.Paused or DownloadState.Failed,
            DownloadFilter.Completed => snap.State == DownloadState.Completed,
            _ => true
        };

        if (!filterMatch)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(SearchQuery))
        {
            return true;
        }

        var query = SearchQuery.Trim();
        return snap.FileName.Contains(query, StringComparison.OrdinalIgnoreCase)
               || snap.Url.Contains(query, StringComparison.OrdinalIgnoreCase)
               || snap.ResolvedUrl.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void NotifyEmptyState()
    {
        OnPropertyChanged(nameof(EmptyStateVisibility));
        OnPropertyChanged(nameof(EmptyStateTitle));
        OnPropertyChanged(nameof(EmptyStateSubtitle));
    }
}
