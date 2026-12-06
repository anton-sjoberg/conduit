using Conduit.Core.Models;

namespace Conduit.Core.Engine;

internal sealed class SegmentState
{
    public int Id { get; }
    public long StartOffset { get; }
    public long CurrentOffset;
    public long ReservedEndOffset;
    public long EndOffset;
    public bool IsActive;
    public bool IsCompleted;

    public SegmentState(int id, long startOffset, long endOffset, long? currentOffset = null)
    {
        Id = id;
        StartOffset = startOffset;
        EndOffset = endOffset;
        CurrentOffset = currentOffset ?? startOffset;
        ReservedEndOffset = CurrentOffset;
        IsCompleted = CurrentOffset > EndOffset;
    }

    public long RemainingUnreservedBytes
    {
        get
        {
            var effectiveStart = Math.Max(CurrentOffset, ReservedEndOffset);
            return EndOffset >= effectiveStart ? EndOffset - effectiveStart + 1 : 0;
        }
    }

    public SegmentSnapshot ToSnapshot() => new(
        Id,
        StartOffset,
        CurrentOffset,
        EndOffset,
        IsActive);

    public PersistedSegment ToPersisted() => new()
    {
        Id = Id,
        StartOffset = StartOffset,
        CurrentOffset = CurrentOffset,
        EndOffset = EndOffset
    };
}
