using Conduit.Core.Models;
using Conduit.Core.Utilities;

namespace Conduit.Core.Persistence;

public sealed class SettingsStore
{
    private readonly string _settingsPath;

    public SettingsStore(string? dataDirectory = null)
    {
        var dir = dataDirectory ?? GetDefaultDataDirectory();
        _settingsPath = Path.Combine(dir, "settings.json");
    }

    public string SettingsPath => _settingsPath;

    public static string GetDefaultDataDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Conduit");

    public ConduitSettings Load()
    {
        try
        {
            if (!File.Exists(_settingsPath))
            {
                return new ConduitSettings();
            }

            using var fs = new FileStream(_settingsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var loaded = System.Text.Json.JsonSerializer.Deserialize(fs, ConduitJsonContext.Default.ConduitSettings);
            return loaded?.Clone() ?? new ConduitSettings();
        }
        catch
        {
            return new ConduitSettings();
        }
    }

    public async Task<ConduitSettings> LoadAsync(CancellationToken ct = default)
    {
        try
        {
            var loaded = await AtomicFileWriter.ReadJsonAsync(_settingsPath, ConduitJsonContext.Default.ConduitSettings, ct).ConfigureAwait(false);
            return loaded?.Clone() ?? new ConduitSettings();
        }
        catch
        {
            return new ConduitSettings();
        }
    }

    public Task SaveAsync(ConduitSettings settings, CancellationToken ct = default) =>
        AtomicFileWriter.WriteJsonAtomicAsync(_settingsPath, settings.Clone(), ConduitJsonContext.Default.ConduitSettings, ct);
}
