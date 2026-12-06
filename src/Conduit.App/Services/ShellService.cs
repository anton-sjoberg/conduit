using System.Diagnostics;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Conduit.App.Services;

public sealed class ShellService
{
    public void OpenFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = filePath,
                UseShellExecute = true
            });
        }
        catch
        {
        }
    }

    public void OpenContainingFolder(string? filePath, string? fallbackDirectory = null)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{filePath}\"",
                    UseShellExecute = true
                });
                return;
            }

            var dir = !string.IsNullOrWhiteSpace(filePath)
                ? Path.GetDirectoryName(filePath)
                : fallbackDirectory;

            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = dir,
                    UseShellExecute = true
                });
            }
        }
        catch
        {
        }
    }

    public void CopyText(string text)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
        }
        catch
        {
        }
    }

    public async Task<string?> TryGetClipboardHttpUrlAsync()
    {
        try
        {
            var content = Clipboard.GetContent();
            if (content.Contains(StandardDataFormats.WebLink))
            {
                var uri = await content.GetWebLinkAsync();
                if (uri is not null && FormatHelper.TryNormalizeHttpUrl(uri.ToString(), out var normalized))
                {
                    return normalized;
                }
            }

            if (content.Contains(StandardDataFormats.Text))
            {
                var text = await content.GetTextAsync();
                if (FormatHelper.TryNormalizeHttpUrl(text, out var normalized))
                {
                    return normalized;
                }
            }
        }
        catch
        {
        }

        return null;
    }

    public async Task<string?> PickFolderAsync(nint windowHandle)
    {
        var picker = new FolderPicker
        {
            SuggestedStartLocation = PickerLocationId.Downloads
        };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, windowHandle);

        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }
}
