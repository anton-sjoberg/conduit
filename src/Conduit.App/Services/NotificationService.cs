using Conduit.Core.Models;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace Conduit.App.Services;

public sealed class NotificationService : IDisposable
{
    private readonly ShellService _shellService;
    private bool _isRegistered;

    public NotificationService(ShellService shellService)
    {
        _shellService = shellService;
    }

    public void Initialize()
    {
        if (_isRegistered)
        {
            return;
        }

        try
        {
            var manager = AppNotificationManager.Default;
            manager.NotificationInvoked += OnNotificationInvoked;
            manager.Register();
            _isRegistered = true;
        }
        catch
        {
            _isRegistered = false;
        }
    }

    public void ShowDownloadCompleted(DownloadSnapshot snapshot)
    {
        if (!_isRegistered)
        {
            return;
        }

        try
        {
            var filePath = snapshot.FinalFilePath ?? string.Empty;
            var sizeText = FormatHelper.FormatBytes(snapshot.TotalBytes ?? snapshot.BytesDownloaded);

            var builder = new AppNotificationBuilder()
                .AddText("Download complete")
                .AddText($"{snapshot.FileName} ({sizeText})")
                .AddArgument("action", "openFolder")
                .AddArgument("path", filePath)
                .AddButton(new AppNotificationButton("Open file")
                    .AddArgument("action", "openFile")
                    .AddArgument("path", filePath))
                .AddButton(new AppNotificationButton("Open folder")
                    .AddArgument("action", "openFolder")
                    .AddArgument("path", filePath));

            AppNotificationManager.Default.Show(builder.BuildNotification());
        }
        catch
        {
        }
    }

    private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        try
        {
            args.Arguments.TryGetValue("action", out var action);
            args.Arguments.TryGetValue("path", out var path);

            if (string.Equals(action, "openFile", StringComparison.OrdinalIgnoreCase))
            {
                _shellService.OpenFile(path);
            }
            else if (string.Equals(action, "openFolder", StringComparison.OrdinalIgnoreCase))
            {
                _shellService.OpenContainingFolder(path);
            }
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (!_isRegistered)
        {
            return;
        }

        try
        {
            AppNotificationManager.Default.NotificationInvoked -= OnNotificationInvoked;
            AppNotificationManager.Default.Unregister();
        }
        catch
        {
        }

        _isRegistered = false;
    }
}
