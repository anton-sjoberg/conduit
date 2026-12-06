using Conduit.Core.Models;
using Conduit.Core.Utilities;

namespace Conduit.Core.Persistence;

public sealed class CatalogStore
{
    private readonly string _catalogPath;

    public CatalogStore(string? dataDirectory = null)
    {
        var dir = dataDirectory ?? SettingsStore.GetDefaultDataDirectory();
        _catalogPath = Path.Combine(dir, "history.json");
    }

    public string CatalogPath => _catalogPath;

    public async Task<List<DownloadCatalogEntry>> LoadAsync(CancellationToken ct = default)
    {
        try
        {
            var catalog = await AtomicFileWriter.ReadJsonAsync(_catalogPath, ConduitJsonContext.Default.DownloadCatalogFile, ct).ConfigureAwait(false);
            return catalog?.Downloads ?? [];
        }
        catch
        {
            return [];
        }
    }

    public Task SaveAsync(IEnumerable<DownloadCatalogEntry> entries, CancellationToken ct = default)
    {
        var file = new DownloadCatalogFile
        {
            SchemaVersion = 1,
            Downloads = entries.ToList()
        };

        return AtomicFileWriter.WriteJsonAtomicAsync(_catalogPath, file, ConduitJsonContext.Default.DownloadCatalogFile, ct);
    }
}
