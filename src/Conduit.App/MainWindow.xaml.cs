using Conduit.App.Dialogs;
using Conduit.App.Pages;
using Conduit.App.Services;
using Conduit.App.ViewModels;
using Conduit.Core.Engine;
using Conduit.Core.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using WinRT.Interop;

namespace Conduit.App;

public sealed partial class MainWindow : Window
{
    private readonly DownloadManager _downloadManager;
    private readonly ShellService _shellService;
    private readonly NotificationService _notificationService;
    private readonly SettingsViewModel _settingsViewModel;
    private bool _isDialogOpen;
    private bool _isClosing;

    public MainViewModel ViewModel { get; }
    public nint WindowHandle { get; }

    public MainWindow()
    {
        ViewModel = App.Services.GetRequiredService<MainViewModel>();
        _downloadManager = App.Services.GetRequiredService<DownloadManager>();
        _shellService = App.Services.GetRequiredService<ShellService>();
        _notificationService = App.Services.GetRequiredService<NotificationService>();
        _settingsViewModel = App.Services.GetRequiredService<SettingsViewModel>();

        InitializeComponent();

        WindowHandle = WindowNative.GetWindowHandle(this);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.SetIcon("Assets/AppIcon.ico");

        AppWindow.Resize(new SizeInt32(1120, 740));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.PreferredMinimumWidth = 640;
            presenter.PreferredMinimumHeight = 480;
        }

        ViewModel.AttachDispatcher(DispatcherQueue);
        _settingsViewModel.ThemeChanged += ApplyTheme;

        Clipboard.ContentChanged += OnClipboardContentChanged;
        Activated += OnWindowActivated;
        Closed += OnWindowClosed;

        NavFrame.Navigate(typeof(DownloadsPage), DownloadFilter.All);
    }

    public void ApplySettingsAfterLoad(ConduitSettings settings)
    {
        ApplyTheme(settings.AppTheme);
        RestoreWindowBounds(settings);
    }

    public void ApplyTheme(string themeName)
    {
        var requested = themeName switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };

        RootGrid.RequestedTheme = requested;

        try
        {
            AppWindow.TitleBar.PreferredTheme = themeName switch
            {
                "Light" => TitleBarTheme.Light,
                "Dark" => TitleBarTheme.Dark,
                _ => TitleBarTheme.UseDefaultAppMode
            };
        }
        catch
        {
        }
    }

    public async Task ShowAddDownloadDialogAsync(string? initialUrl = null, string? initialTorrentFilePath = null)
    {
        if (_isDialogOpen || RootGrid.XamlRoot is null)
        {
            return;
        }

        _isDialogOpen = true;
        try
        {
            var dialog = new AddDownloadDialog(_downloadManager, _shellService, WindowHandle, initialUrl, initialTorrentFilePath)
            {
                XamlRoot = RootGrid.XamlRoot,
                RequestedTheme = RootGrid.ActualTheme
            };

            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary && dialog.ResultRequest is not null)
            {
                await _downloadManager.EnqueueAsync(dialog.ResultRequest);
                ViewModel.RefreshSnapshotsOnUiThread();

                // If currently on Settings, switch back to All Downloads so user sees the new transfer.
                if (NavFrame.Content is not DownloadsPage)
                {
                    SelectNavTag("all");
                }
            }
        }
        finally
        {
            _isDialogOpen = false;
        }
    }

    private void SelectNavTag(string tag)
    {
        foreach (var item in NavView.MenuItems.OfType<NavigationViewItem>())
        {
            if (string.Equals(item.Tag as string, tag, StringComparison.Ordinal))
            {
                NavView.SelectedItem = item;
                return;
            }
        }
    }

    private void TitleBar_PaneToggleRequested(TitleBar sender, object args)
    {
        NavView.IsPaneOpen = !NavView.IsPaneOpen;
    }

    private void TitleSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        ViewModel.SearchQuery = sender.Text ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(ViewModel.SearchQuery) && NavFrame.Content is not DownloadsPage)
        {
            SelectNavTag("all");
        }
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (NavFrame is null)
        {
            return;
        }

        if (args.IsSettingsSelected)
        {
            NavFrame.Navigate(typeof(SettingsPage));
            return;
        }

        if (args.SelectedItem is NavigationViewItem item)
        {
            var filter = item.Tag switch
            {
                "active" => DownloadFilter.Active,
                "completed" => DownloadFilter.Completed,
                _ => DownloadFilter.All
            };

            if (NavFrame.Content is DownloadsPage)
            {
                ViewModel.ActiveFilter = filter;
            }
            else
            {
                NavFrame.Navigate(typeof(DownloadsPage), filter);
            }
        }
    }

    private async void AddDownloadAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await ShowAddDownloadDialogAsync();
    }

    private void RootGrid_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems) ||
            e.DataView.Contains(StandardDataFormats.WebLink) ||
            e.DataView.Contains(StandardDataFormats.Text))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Download with Conduit";
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.IsGlyphVisible = false;
        }
    }

    private async void RootGrid_Drop(object sender, DragEventArgs e)
    {
        string? droppedTorrentPath = null;
        string? droppedUrl = null;
        try
        {
            if (e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                var items = await e.DataView.GetStorageItemsAsync();
                foreach (var item in items)
                {
                    if (item is StorageFile file &&
                        file.Path.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase))
                    {
                        droppedTorrentPath = file.Path;
                        break;
                    }
                }
            }

            if (droppedTorrentPath is null && e.DataView.Contains(StandardDataFormats.WebLink))
            {
                var uri = await e.DataView.GetWebLinkAsync();
                if (uri is not null && FormatHelper.TryNormalizeDownloadTarget(uri.ToString(), out var normalized, out _))
                {
                    droppedUrl = normalized;
                }
            }

            if (droppedTorrentPath is null && droppedUrl is null && e.DataView.Contains(StandardDataFormats.Text))
            {
                var text = await e.DataView.GetTextAsync();
                if (DownloadRequest.IsLocalTorrentPath(text))
                {
                    droppedTorrentPath = text.Trim().Trim('"');
                }
                else if (FormatHelper.TryNormalizeDownloadTarget(text, out var normalized, out _))
                {
                    droppedUrl = normalized;
                }
            }
        }
        catch
        {
        }

        if (!string.IsNullOrWhiteSpace(droppedTorrentPath))
        {
            await ShowAddDownloadDialogAsync(initialTorrentFilePath: droppedTorrentPath);
        }
        else if (!string.IsNullOrWhiteSpace(droppedUrl))
        {
            await ShowAddDownloadDialogAsync(initialUrl: droppedUrl);
        }
    }

    private void OnClipboardContentChanged(object? sender, object e)
    {
        DispatcherQueue.TryEnqueue(async () => await ViewModel.CheckClipboardForUrlAsync());
    }

    private async void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated)
        {
            await ViewModel.CheckClipboardForUrlAsync();
        }
    }

    private async void ClipboardDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        var url = ViewModel.ClipboardDetectedUrl;
        ViewModel.DismissClipboardBanner();
        if (!string.IsNullOrWhiteSpace(url))
        {
            await ShowAddDownloadDialogAsync(url);
        }
    }

    private void ClipboardInfoBar_CloseButtonClick(InfoBar sender, object args)
    {
        ViewModel.DismissClipboardBanner();
    }

    private void RestoreWindowBounds(ConduitSettings settings)
    {
        try
        {
            var width = Math.Clamp(settings.WindowWidth, 640, 3840);
            var height = Math.Clamp(settings.WindowHeight, 480, 2160);

            if (settings.WindowX.HasValue && settings.WindowY.HasValue)
            {
                var candidate = new RectInt32(settings.WindowX.Value, settings.WindowY.Value, width, height);
                var display = DisplayArea.GetFromRect(candidate, DisplayAreaFallback.Primary);
                var work = display.WorkArea;
                var clampedX = Math.Clamp(candidate.X, work.X, Math.Max(work.X, work.X + work.Width - 200));
                var clampedY = Math.Clamp(candidate.Y, work.Y, Math.Max(work.Y, work.Y + work.Height - 150));
                AppWindow.MoveAndResize(new RectInt32(clampedX, clampedY, width, height));
            }
            else
            {
                AppWindow.Resize(new SizeInt32(width, height));
            }
        }
        catch
        {
        }
    }

    private void SaveWindowBoundsBestEffort()
    {
        try
        {
            var size = AppWindow.Size;
            var pos = AppWindow.Position;
            if (size.Width < 500 || size.Height < 400)
            {
                return;
            }

            var current = _downloadManager.Settings;
            current.WindowWidth = size.Width;
            current.WindowHeight = size.Height;
            current.WindowX = pos.X;
            current.WindowY = pos.Y;
            _downloadManager.UpdateSettingsAsync(current).GetAwaiter().GetResult();
        }
        catch
        {
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        if (_isClosing)
        {
            return;
        }

        _isClosing = true;
        Clipboard.ContentChanged -= OnClipboardContentChanged;
        _settingsViewModel.ThemeChanged -= ApplyTheme;
        ViewModel.StopTimer();

        SaveWindowBoundsBestEffort();

        try
        {
            _downloadManager.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
        }
        catch
        {
        }

        _notificationService.Dispose();
    }
}
