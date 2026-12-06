using Conduit.App.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Conduit.App.Pages;

public sealed partial class DownloadsPage : Page
{
    public MainViewModel ViewModel { get; }

    public DownloadsPage()
    {
        ViewModel = App.Services.GetRequiredService<MainViewModel>();
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is DownloadFilter filter)
        {
            ViewModel.ActiveFilter = filter;
        }
    }

    private async void AddDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindow is not null)
        {
            await App.MainWindow.ShowAddDownloadDialogAsync();
        }
    }

    private async void PauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (GetItem(sender) is { } item)
        {
            await ViewModel.PauseItemAsync(item.Id);
        }
    }

    private async void ResumeButton_Click(object sender, RoutedEventArgs e)
    {
        if (GetItem(sender) is { } item)
        {
            await ViewModel.ResumeItemAsync(item.Id);
        }
    }

    private async void RestartButton_Click(object sender, RoutedEventArgs e)
    {
        if (GetItem(sender) is { } item)
        {
            await ViewModel.RestartItemAsync(item.Id);
        }
    }

    private async void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (GetItem(sender) is { } item)
        {
            await ViewModel.CancelItemAsync(item.Id);
        }
    }

    private void OpenFileButton_Click(object sender, RoutedEventArgs e)
    {
        if (GetItem(sender) is { } item)
        {
            ViewModel.Shell.OpenFile(item.FinalFilePath);
        }
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (GetItem(sender) is { } item)
        {
            ViewModel.Shell.OpenContainingFolder(item.FinalFilePath, item.DestinationDirectory);
        }
    }

    private void CopyUrlButton_Click(object sender, RoutedEventArgs e)
    {
        if (GetItem(sender) is { } item)
        {
            ViewModel.Shell.CopyText(item.Url);
        }
    }

    private async void RemoveButton_Click(object sender, RoutedEventArgs e)
    {
        if (GetItem(sender) is { } item)
        {
            await ViewModel.RemoveItemAsync(item.Id);
        }
    }

    private static DownloadItemViewModel? GetItem(object sender) =>
        (sender as FrameworkElement)?.DataContext as DownloadItemViewModel;
}
