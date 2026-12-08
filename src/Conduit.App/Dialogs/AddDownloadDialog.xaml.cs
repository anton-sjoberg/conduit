using Conduit.App.Services;
using Conduit.Core.Engine;
using Conduit.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Conduit.App.Dialogs;

public sealed partial class AddDownloadDialog : ContentDialog
{
    private static readonly SolidColorBrush SupportedBg = new(Color.FromArgb(32, 16, 185, 129));
    private static readonly SolidColorBrush SupportedFg = new(Color.FromArgb(255, 16, 185, 129));
    private static readonly SolidColorBrush SingleBg = new(Color.FromArgb(36, 245, 158, 11));
    private static readonly SolidColorBrush SingleFg = new(Color.FromArgb(255, 217, 119, 6));
    private static readonly SolidColorBrush TorrentBg = new(Color.FromArgb(36, 139, 92, 246));
    private static readonly SolidColorBrush TorrentFg = new(Color.FromArgb(255, 167, 139, 250));

    private readonly DownloadManager _downloadManager;
    private readonly ShellService _shellService;
    private readonly nint _windowHandle;
    private CancellationTokenSource? _debounceCts;
    private DownloadProbeResult? _lastHttpProbe;
    private TorrentProbeResult? _lastTorrentProbe;
    private string? _lastProbedTarget;
    private string? _selectedTorrentFilePath;

    public DownloadRequest? ResultRequest { get; private set; }

    public AddDownloadDialog(
        DownloadManager downloadManager,
        ShellService shellService,
        nint windowHandle,
        string? initialUrl = null,
        string? initialTorrentFilePath = null)
    {
        InitializeComponent();

        _downloadManager = downloadManager;
        _shellService = shellService;
        _windowHandle = windowHandle;

        var settings = _downloadManager.Settings;
        FolderTextBox.Text = settings.DefaultDownloadDirectory;
        ConnectionsSlider.Value = Math.Clamp(settings.DefaultConnectionsPerDownload, 1, 16);
        ConnectionsValueText.Text = ((int)ConnectionsSlider.Value).ToString();

        Loaded += async (_, _) => await OnLoadedAsync(initialUrl, initialTorrentFilePath);
        Closed += (_, _) => CancelPendingProbe();
    }

    private async Task OnLoadedAsync(string? initialUrl, string? initialTorrentFilePath)
    {
        if (!string.IsNullOrWhiteSpace(initialTorrentFilePath) && File.Exists(initialTorrentFilePath))
        {
            await LoadTorrentFileSelectionAsync(initialTorrentFilePath);
            return;
        }

        if (!string.IsNullOrWhiteSpace(initialUrl))
        {
            if (DownloadRequest.IsLocalTorrentPath(initialUrl))
            {
                await LoadTorrentFileSelectionAsync(initialUrl.Trim().Trim('"'));
                return;
            }

            if (FormatHelper.TryNormalizeDownloadTarget(initialUrl, out var normalizedInitial, out _))
            {
                UrlTextBox.Text = normalizedInitial;
                UrlTextBox.SelectAll();
                return;
            }
        }

        var clipboardTarget = await _shellService.TryGetClipboardDownloadTargetAsync();
        if (!string.IsNullOrWhiteSpace(clipboardTarget))
        {
            UrlTextBox.Text = clipboardTarget;
            UrlTextBox.SelectAll();
        }
    }

    private async void OpenTorrentButton_Click(object sender, RoutedEventArgs e)
    {
        var path = await _shellService.PickTorrentFileAsync(_windowHandle);
        if (!string.IsNullOrWhiteSpace(path))
        {
            await LoadTorrentFileSelectionAsync(path);
        }
    }

    private async Task LoadTorrentFileSelectionAsync(string filePath)
    {
        _selectedTorrentFilePath = filePath;
        UrlTextBox.Text = filePath;
        await InspectLocalTorrentFileAsync(filePath);
    }

    private void UrlTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var raw = UrlTextBox.Text?.Trim() ?? string.Empty;
        CancelPendingProbe();

        if (!string.Equals(raw, _selectedTorrentFilePath, StringComparison.OrdinalIgnoreCase))
        {
            _selectedTorrentFilePath = null;
        }

        if (!string.Equals(raw, _lastProbedTarget, StringComparison.OrdinalIgnoreCase))
        {
            _lastHttpProbe = null;
            _lastTorrentProbe = null;
            _lastProbedTarget = null;
        }

        if (DownloadRequest.IsLocalTorrentPath(raw))
        {
            var path = raw.Trim('"');
            _selectedTorrentFilePath = path;
            HttpOptionsPanel.Visibility = Visibility.Collapsed;
            ProbeButton.Visibility = Visibility.Collapsed;
            IsPrimaryButtonEnabled = true;
            _ = InspectLocalTorrentFileAsync(path);
            return;
        }

        if (FormatHelper.TryNormalizeDownloadTarget(raw, out var normalized, out var isMagnet))
        {
            IsPrimaryButtonEnabled = true;
            if (isMagnet)
            {
                HttpOptionsPanel.Visibility = Visibility.Collapsed;
                ProbeButton.Visibility = Visibility.Collapsed;
                InspectMagnetLink(normalized);
            }
            else
            {
                HttpOptionsPanel.Visibility = Visibility.Visible;
                ProbeButton.Visibility = Visibility.Visible;
                ProbeButton.IsEnabled = true;
                _debounceCts = new CancellationTokenSource();
                _ = DebouncedHttpProbeAsync(normalized, _debounceCts.Token);
            }

            return;
        }

        HttpOptionsPanel.Visibility = Visibility.Visible;
        ProbeButton.Visibility = Visibility.Visible;
        ProbeButton.IsEnabled = false;
        IsPrimaryButtonEnabled = false;
        ProbePreviewCard.Visibility = Visibility.Collapsed;
    }

    private async void ProbeButton_Click(object sender, RoutedEventArgs e)
    {
        if (!FormatHelper.TryNormalizeHttpUrl(UrlTextBox.Text, out var normalized))
        {
            return;
        }

        CancelPendingProbe();
        _debounceCts = new CancellationTokenSource();
        await ExecuteHttpProbeAsync(normalized, _debounceCts.Token);
    }

    private async Task InspectLocalTorrentFileAsync(string filePath)
    {
        ProbePreviewCard.Visibility = Visibility.Visible;
        ProbeProgressRing.IsActive = true;
        ProbeProgressRing.Visibility = Visibility.Visible;
        ProbeStatusIcon.Visibility = Visibility.Collapsed;
        RangeBadge.Visibility = Visibility.Collapsed;
        ProbeTitleText.Text = "Reading .torrent metadata...";
        ProbeSizeText.Text = Path.GetFileName(filePath);

        try
        {
            var result = await _downloadManager.ProbeTorrentFileAsync(filePath);
            _lastTorrentProbe = result;
            _lastProbedTarget = filePath;

            ProbeProgressRing.IsActive = false;
            ProbeProgressRing.Visibility = Visibility.Collapsed;
            ProbeStatusIcon.Glyph = result.FileCount > 1 ? "\uE8B7" : FormatHelper.GetFileIconGlyph(result.Name);
            ProbeStatusIcon.Visibility = Visibility.Visible;

            ProbeTitleText.Text = result.Name;
            var sizeStr = result.TotalBytes.HasValue ? FormatHelper.FormatBytes(result.TotalBytes.Value) : "Unknown size";
            var filesStr = result.FileCount == 1 ? "1 file" : $"{result.FileCount} files";
            ProbeSizeText.Text = $"{sizeStr} · {filesStr}";

            RangeBadge.Visibility = Visibility.Visible;
            RangeBadge.Background = TorrentBg;
            RangeBadgeText.Foreground = TorrentFg;
            RangeBadgeText.Text = "BitTorrent";
        }
        catch (Exception ex)
        {
            IsPrimaryButtonEnabled = false;
            ProbeProgressRing.IsActive = false;
            ProbeProgressRing.Visibility = Visibility.Collapsed;
            ProbeStatusIcon.Glyph = "\uE7BA";
            ProbeStatusIcon.Visibility = Visibility.Visible;
            RangeBadge.Visibility = Visibility.Collapsed;
            ProbeTitleText.Text = "Invalid .torrent file";
            ProbeSizeText.Text = ex.Message;
        }
    }

    private void InspectMagnetLink(string magnetUri)
    {
        ProbePreviewCard.Visibility = Visibility.Visible;
        ProbeProgressRing.IsActive = false;
        ProbeProgressRing.Visibility = Visibility.Collapsed;
        ProbeStatusIcon.Visibility = Visibility.Visible;

        try
        {
            var result = _downloadManager.ProbeMagnetLink(magnetUri);
            _lastTorrentProbe = result;
            _lastProbedTarget = magnetUri;

            ProbeStatusIcon.Glyph = "\uE774";
            ProbeTitleText.Text = result.Name;

            var trackers = result.TrackerCount > 0 ? $"{result.TrackerCount} trackers" : "DHT / PEX";
            var hashPrefix = result.InfoHash.Length > 12 ? result.InfoHash[..12] : result.InfoHash;
            ProbeSizeText.Text = result.TotalBytes.HasValue
                ? $"{FormatHelper.FormatBytes(result.TotalBytes.Value)} · {trackers}"
                : $"Hash {hashPrefix}… · {trackers}";

            RangeBadge.Visibility = Visibility.Visible;
            RangeBadge.Background = TorrentBg;
            RangeBadgeText.Foreground = TorrentFg;
            RangeBadgeText.Text = "Magnet link";
        }
        catch (Exception ex)
        {
            IsPrimaryButtonEnabled = false;
            ProbeStatusIcon.Glyph = "\uE7BA";
            RangeBadge.Visibility = Visibility.Collapsed;
            ProbeTitleText.Text = "Invalid magnet link";
            ProbeSizeText.Text = ex.Message;
        }
    }

    private async Task DebouncedHttpProbeAsync(string url, CancellationToken ct)
    {
        try
        {
            await Task.Delay(450, ct);
            await ExecuteHttpProbeAsync(url, ct);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ExecuteHttpProbeAsync(string url, CancellationToken ct)
    {
        ProbePreviewCard.Visibility = Visibility.Visible;
        ProbeProgressRing.IsActive = true;
        ProbeProgressRing.Visibility = Visibility.Visible;
        ProbeStatusIcon.Visibility = Visibility.Collapsed;
        RangeBadge.Visibility = Visibility.Collapsed;
        ProbeTitleText.Text = "Probing remote metadata...";
        ProbeSizeText.Text = FormatHelper.GetHostDisplay(url);

        try
        {
            var headers = BuildCustomHeaders();
            var result = await _downloadManager.ProbeAsync(url, headers, ct);
            ct.ThrowIfCancellationRequested();

            _lastHttpProbe = result;
            _lastProbedTarget = url;

            ProbeProgressRing.IsActive = false;
            ProbeProgressRing.Visibility = Visibility.Collapsed;
            ProbeStatusIcon.Glyph = FormatHelper.GetFileIconGlyph(result.FileName);
            ProbeStatusIcon.Visibility = Visibility.Visible;

            ProbeTitleText.Text = result.FileName;
            ProbeSizeText.Text = result.TotalBytes.HasValue
                ? FormatHelper.FormatBytes(result.TotalBytes.Value)
                : "Unknown file size";

            RangeBadge.Visibility = Visibility.Visible;
            if (result.SupportsRanges)
            {
                RangeBadge.Background = SupportedBg;
                RangeBadgeText.Foreground = SupportedFg;
                RangeBadgeText.Text = "Multi-connection";
            }
            else
            {
                RangeBadge.Background = SingleBg;
                RangeBadgeText.Foreground = SingleFg;
                RangeBadgeText.Text = "Single stream";
            }

            if (string.IsNullOrWhiteSpace(FileNameTextBox.PlaceholderText) ||
                FileNameTextBox.PlaceholderText.StartsWith("Leave blank", StringComparison.Ordinal))
            {
                FileNameTextBox.PlaceholderText = result.FileName;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ProbeProgressRing.IsActive = false;
            ProbeProgressRing.Visibility = Visibility.Collapsed;
            ProbeStatusIcon.Glyph = "\uE7BA";
            ProbeStatusIcon.Visibility = Visibility.Visible;
            RangeBadge.Visibility = Visibility.Collapsed;
            ProbeTitleText.Text = "Preview unavailable";
            ProbeSizeText.Text = ex.Message;
        }
    }

    private async void BrowseFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var picked = await _shellService.PickFolderAsync(_windowHandle);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            FolderTextBox.Text = picked;
        }
    }

    private void ConnectionsSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (ConnectionsValueText is not null)
        {
            ConnectionsValueText.Text = ((int)e.NewValue).ToString();
        }
    }

    private void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var folder = string.IsNullOrWhiteSpace(FolderTextBox.Text)
            ? _downloadManager.Settings.DefaultDownloadDirectory
            : FolderTextBox.Text.Trim();

        var raw = UrlTextBox.Text?.Trim() ?? string.Empty;

        if (!string.IsNullOrWhiteSpace(_selectedTorrentFilePath) && File.Exists(_selectedTorrentFilePath))
        {
            ResultRequest = new DownloadRequest
            {
                TorrentFilePath = _selectedTorrentFilePath,
                DestinationDirectory = folder,
                PrefetchedTorrentProbe = _lastTorrentProbe
            };
            return;
        }

        if (DownloadRequest.IsLocalTorrentPath(raw))
        {
            ResultRequest = new DownloadRequest
            {
                TorrentFilePath = raw.Trim('"'),
                DestinationDirectory = folder,
                PrefetchedTorrentProbe = _lastTorrentProbe
            };
            return;
        }

        if (!FormatHelper.TryNormalizeDownloadTarget(raw, out var normalized, out var isMagnet))
        {
            args.Cancel = true;
            return;
        }

        if (isMagnet)
        {
            ResultRequest = new DownloadRequest
            {
                Url = normalized,
                DestinationDirectory = folder,
                PrefetchedTorrentProbe = _lastTorrentProbe
            };
            return;
        }

        var customHeaders = BuildCustomHeaders();
        var probe = string.Equals(_lastProbedTarget, normalized, StringComparison.OrdinalIgnoreCase)
            ? _lastHttpProbe
            : null;

        ResultRequest = new DownloadRequest
        {
            Url = normalized,
            DestinationDirectory = folder,
            FileNameOverride = string.IsNullOrWhiteSpace(FileNameTextBox.Text) ? null : FileNameTextBox.Text.Trim(),
            ConnectionCount = Math.Clamp((int)ConnectionsSlider.Value, 1, 16),
            CustomHeaders = customHeaders,
            PrefetchedProbe = probe
        };
    }

    private Dictionary<string, string>? BuildCustomHeaders()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(RefererTextBox.Text))
        {
            headers["Referer"] = RefererTextBox.Text.Trim();
        }

        if (!string.IsNullOrWhiteSpace(UserAgentTextBox.Text))
        {
            headers["User-Agent"] = UserAgentTextBox.Text.Trim();
        }

        if (!string.IsNullOrWhiteSpace(CookieTextBox.Text))
        {
            headers["Cookie"] = CookieTextBox.Text.Trim();
        }

        if (!string.IsNullOrWhiteSpace(ExtraHeadersTextBox.Text))
        {
            var lines = ExtraHeadersTextBox.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                var sep = line.IndexOf(':');
                if (sep > 0)
                {
                    var key = line[..sep].Trim();
                    var val = line[(sep + 1)..].Trim();
                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        headers[key] = val;
                    }
                }
            }
        }

        return headers.Count > 0 ? headers : null;
    }

    private void CancelPendingProbe()
    {
        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        _debounceCts = null;
    }
}
