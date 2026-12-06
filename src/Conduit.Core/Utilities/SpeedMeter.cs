using System.Diagnostics;

namespace Conduit.Core.Utilities;

public sealed class SpeedMeter
{
    private const int BucketCount = 10;
    private const double BucketDurationMs = 100.0;
    private const double EmaAlpha = 0.35;

    private readonly Lock _lock = new();
    private readonly long[] _bucketBytes = new long[BucketCount];
    private readonly long[] _bucketIds = new long[BucketCount];
    private double _smoothedBytesPerSecond;
    private long _lastActivityTimestamp;

    public void RecordBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var bucketId = GetBucketId(now);
        var slot = (int)(bucketId % BucketCount);

        lock (_lock)
        {
            if (_bucketIds[slot] != bucketId)
            {
                _bucketIds[slot] = bucketId;
                _bucketBytes[slot] = bytes;
            }
            else
            {
                _bucketBytes[slot] += bytes;
            }

            _lastActivityTimestamp = now;
        }
    }

    public double GetSpeedBytesPerSecond()
    {
        var now = Stopwatch.GetTimestamp();
        var currentBucketId = GetBucketId(now);

        lock (_lock)
        {
            if (_lastActivityTimestamp == 0)
            {
                return 0;
            }

            var idleSeconds = Stopwatch.GetElapsedTime(_lastActivityTimestamp, now).TotalSeconds;
            if (idleSeconds > 3.0)
            {
                _smoothedBytesPerSecond = 0;
                return 0;
            }

            long windowBytes = 0;
            var minValidBucket = currentBucketId - (BucketCount - 1);
            for (var i = 0; i < BucketCount; i++)
            {
                if (_bucketIds[i] >= minValidBucket && _bucketIds[i] <= currentBucketId)
                {
                    windowBytes += _bucketBytes[i];
                }
            }

            var instantSpeed = windowBytes / ((BucketCount * BucketDurationMs) / 1000.0);
            _smoothedBytesPerSecond = _smoothedBytesPerSecond <= 0.1
                ? instantSpeed
                : (_smoothedBytesPerSecond * (1.0 - EmaAlpha)) + (instantSpeed * EmaAlpha);

            return _smoothedBytesPerSecond < 1.0 ? 0 : _smoothedBytesPerSecond;
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            Array.Clear(_bucketBytes);
            Array.Clear(_bucketIds);
            _smoothedBytesPerSecond = 0;
            _lastActivityTimestamp = 0;
        }
    }

    private static long GetBucketId(long timestamp)
    {
        var ms = (timestamp * 1000.0) / Stopwatch.Frequency;
        return (long)(ms / BucketDurationMs);
    }
}
