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

    private readonly DownloadManager _downloadManager;
    private readonly ShellService _shellService;
    private readonly nint _windowHandle;
    private CancellationTokenSource? _debounceCts;
    private DownloadProbeResult? _lastProbe;
    private string? _lastProbedUrl;

    public DownloadRequest? ResultRequest { get; private set; }

    public AddDownloadDialog(
        DownloadManager downloadManager,
        ShellService shellService,
        nint windowHandle,
        string? initialUrl = null)
    {
        InitializeComponent();

        _downloadManager = downloadManager;
        _shellService = shellService;
        _windowHandle = windowHandle;

        var settings = _downloadManager.Settings;
        FolderTextBox.Text = settings.DefaultDownloadDirectory;
        ConnectionsSlider.Value = Math.Clamp(settings.DefaultConnectionsPerDownload, 1, 16);
        ConnectionsValueText.Text = ((int)ConnectionsSlider.Value).ToString();

        Loaded += async (_, _) => await OnLoadedAsync(initialUrl);
        Closed += (_, _) => CancelPendingProbe();
    }

    private async Task OnLoadedAsync(string? initialUrl)
    {
        if (!string.IsNullOrWhiteSpace(initialUrl) &&
            FormatHelper.TryNormalizeHttpUrl(initialUrl, out var normalizedInitial))
        {
            UrlTextBox.Text = normalizedInitial;
            UrlTextBox.SelectAll();
            return;
        }

        var clipboardUrl = await _shellService.TryGetClipboardHttpUrlAsync();
        if (!string.IsNullOrWhiteSpace(clipboardUrl))
        {
            UrlTextBox.Text = clipboardUrl;
            UrlTextBox.SelectAll();
        }
    }

    private void UrlTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var valid = FormatHelper.TryNormalizeHttpUrl(UrlTextBox.Text, out var normalized);
        IsPrimaryButtonEnabled = valid;
        ProbeButton.IsEnabled = valid;

        if (!string.Equals(normalized, _lastProbedUrl, StringComparison.OrdinalIgnoreCase))
        {
            _lastProbe = null;
            _lastProbedUrl = null;
        }

        CancelPendingProbe();

        if (!valid)
        {
            ProbePreviewCard.Visibility = Visibility.Collapsed;
            return;
        }

        _debounceCts = new CancellationTokenSource();
        _ = DebouncedProbeAsync(normalized, _debounceCts.Token);
    }

    private async void ProbeButton_Click(object sender, RoutedEventArgs e)
    {
        if (!FormatHelper.TryNormalizeHttpUrl(UrlTextBox.Text, out var normalized))
        {
            return;
        }

        CancelPendingProbe();
        _debounceCts = new CancellationTokenSource();
        await ExecuteProbeAsync(normalized, _debounceCts.Token);
    }

    private async Task DebouncedProbeAsync(string url, CancellationToken ct)
    {
        try
        {
            await Task.Delay(450, ct);
            await ExecuteProbeAsync(url, ct);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ExecuteProbeAsync(string url, CancellationToken ct)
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

            _lastProbe = result;
            _lastProbedUrl = url;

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
        if (!FormatHelper.TryNormalizeHttpUrl(UrlTextBox.Text, out var normalized))
        {
            args.Cancel = true;
            return;
        }

        var folder = string.IsNullOrWhiteSpace(FolderTextBox.Text)
            ? _downloadManager.Settings.DefaultDownloadDirectory
            : FolderTextBox.Text.Trim();

        var customHeaders = BuildCustomHeaders();
        var probe = string.Equals(_lastProbedUrl, normalized, StringComparison.OrdinalIgnoreCase)
            ? _lastProbe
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
