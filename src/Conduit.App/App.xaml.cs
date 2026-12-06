using Conduit.App.Services;
using Conduit.App.ViewModels;
using Conduit.Core.Engine;
using Conduit.Core.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;

namespace Conduit.App;

public partial class App : Application
{
    public static IServiceProvider Services { get; private set; } = null!;
    public static MainWindow? MainWindow { get; private set; }

    public App()
    {
        ApplySavedStartupTheme();
        InitializeComponent();

        var serviceCollection = new ServiceCollection();
        ConfigureServices(serviceCollection);
        Services = serviceCollection.BuildServiceProvider();

        UnhandledException += OnUnhandledException;
    }

    private void ApplySavedStartupTheme()
    {
        try
        {
            var settings = new SettingsStore().Load();
            if (settings.AppTheme == "Light")
            {
                RequestedTheme = ApplicationTheme.Light;
            }
            else if (settings.AppTheme == "Dark")
            {
                RequestedTheme = ApplicationTheme.Dark;
            }
        }
        catch
        {
        }
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<DownloadManager>(_ => new DownloadManager());
        services.AddSingleton<ShellService>();
        services.AddSingleton<NotificationService>();
        services.AddSingleton<MainViewModel>();
        services.AddSingleton<SettingsViewModel>();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            var notifications = Services.GetRequiredService<NotificationService>();
            notifications.Initialize();

            var downloadManager = Services.GetRequiredService<DownloadManager>();
            downloadManager.DownloadCompleted += snapshot => notifications.ShowDownloadCompleted(snapshot);

            MainWindow = new MainWindow();
            MainWindow.Activate();

            _ = InitializeEngineAsync(downloadManager, MainWindow);
        }
        catch (Exception ex)
        {
            LogException("OnLaunched", ex);
            throw;
        }
    }

    private static async Task InitializeEngineAsync(DownloadManager manager, MainWindow window)
    {
        try
        {
            await manager.InitializeAsync();
            window.DispatcherQueue.TryEnqueue(() =>
            {
                Services.GetRequiredService<SettingsViewModel>().LoadFromManager();
                window.ApplySettingsAfterLoad(manager.Settings);
                Services.GetRequiredService<MainViewModel>().RefreshSnapshotsOnUiThread();
            });
        }
        catch (Exception ex)
        {
            LogException("InitializeEngineAsync", ex);
        }
    }

    private static void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        LogException("UnhandledException", e.Exception);
    }

    internal static void LogException(string context, Exception ex)
    {
        try
        {
            var dir = SettingsStore.GetDefaultDataDirectory();
            Directory.CreateDirectory(dir);
            var logPath = Path.Combine(dir, "crash.log");
            var entry = $"[{DateTimeOffset.Now:O}] {context}: {ex}{Environment.NewLine}{Environment.NewLine}";
            File.AppendAllText(logPath, entry);
        }
        catch
        {
        }
    }
}
