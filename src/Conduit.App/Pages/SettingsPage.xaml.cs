using Conduit.App.Services;
using Conduit.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Conduit.App.Pages;

public sealed partial class SettingsPage : Page
{
    private readonly ShellService _shellService;

    public SettingsViewModel ViewModel { get; }

    public SettingsPage()
    {
        ViewModel = App.Services.GetRequiredService<SettingsViewModel>();
        _shellService = App.Services.GetRequiredService<ShellService>();
        InitializeComponent();
    }

    private async void BrowseDefaultFolder_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is null)
        {
            return;
        }

        var picked = await _shellService.PickFolderAsync(App.MainWindow.WindowHandle);
        if (!string.IsNullOrWhiteSpace(picked))
        {
            ViewModel.DefaultDownloadDirectory = picked;
        }
    }
}
