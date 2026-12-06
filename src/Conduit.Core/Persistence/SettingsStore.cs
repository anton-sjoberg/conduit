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

    public async Task<ConduitSettings> LoadAsync(CancellationToken ct = default)
    {
        try
        {
            var loaded = await AtomicFileWriter.ReadJsonAsync<ConduitSettings>(_settingsPath, ct).ConfigureAwait(false);
            return loaded?.Clone() ?? new ConduitSettings();
        }
        catch
        {
            return new ConduitSettings();
        }
    }

    public Task SaveAsync(ConduitSettings settings, CancellationToken ct = default) =>
        AtomicFileWriter.WriteJsonAtomicAsync(_settingsPath, settings.Clone(), ct);
}
