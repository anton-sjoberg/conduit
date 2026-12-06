namespace Conduit.Core.Models;

public readonly record struct SegmentSnapshot(
    int Id,
    long StartOffset,
    long CurrentOffset,
    long EndOffset,
    bool IsActive)
{
    public long TotalBytes => EndOffset >= StartOffset ? EndOffset - StartOffset + 1 : 0;
    public long BytesDownloaded => Math.Clamp(CurrentOffset - StartOffset, 0, TotalBytes);
    public bool IsCompleted => TotalBytes > 0 && CurrentOffset > EndOffset;
}
