using Conduit.Core.Models;

namespace Conduit.Core.Engine;

internal interface IDownloadJob
{
    Guid Id { get; }
    DownloadKind Kind { get; }
    DownloadState State { get; }

    DownloadSnapshot GetSnapshot();
    DownloadCatalogEntry ToCatalogEntry();
    bool TryMarkQueued();
    Task PauseAsync();
    Task CancelAsync(bool deletePartialFiles);
    Task ResetForRestartAsync();
    Task RunAsync(CancellationToken managerShutdownToken);
    Task RemoveCleanupAsync(bool deleteDownloadedData);
}
