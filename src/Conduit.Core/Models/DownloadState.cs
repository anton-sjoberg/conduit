namespace Conduit.Core.Models;

public enum DownloadState
{
    Queued,
    Probing,
    Downloading,
    Paused,
    Completed,
    Failed,
    Canceled
}
