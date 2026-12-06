using System.Diagnostics;

namespace Conduit.Core.Utilities;

public sealed class TokenBucketRateLimiter
{
    private readonly Lock _lock = new();
    private long _bytesPerSecond;
    private double _availableTokens;
    private double _bucketCapacity;
    private long _lastTimestamp = Stopwatch.GetTimestamp();

    public TokenBucketRateLimiter(long bytesPerSecond = 0)
    {
        SetLimit(bytesPerSecond);
    }

    public long BytesPerSecond => Volatile.Read(ref _bytesPerSecond);

    public void SetLimit(long bytesPerSecond)
    {
        var normalized = bytesPerSecond <= 0 ? 0 : bytesPerSecond;
        lock (_lock)
        {
            _bytesPerSecond = normalized;
            _bucketCapacity = normalized > 0 ? Math.Max(131_072.0, normalized * 0.5) : 0;
            _availableTokens = _bucketCapacity;
            _lastTimestamp = Stopwatch.GetTimestamp();
        }
    }

    public ValueTask WaitAsync(int byteCount, CancellationToken ct)
    {
        if (byteCount <= 0 || Volatile.Read(ref _bytesPerSecond) <= 0)
        {
            return ValueTask.CompletedTask;
        }

        return WaitSlowAsync(byteCount, ct);
    }

    private async ValueTask WaitSlowAsync(int byteCount, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            TimeSpan delay;
            lock (_lock)
            {
                var rate = _bytesPerSecond;
                if (rate <= 0)
                {
                    return;
                }

                var now = Stopwatch.GetTimestamp();
                var elapsedSeconds = Stopwatch.GetElapsedTime(_lastTimestamp, now).TotalSeconds;
                if (elapsedSeconds > 0)
                {
                    _availableTokens = Math.Min(_bucketCapacity, _availableTokens + (elapsedSeconds * rate));
                    _lastTimestamp = now;
                }

                if (_availableTokens >= byteCount)
                {
                    _availableTokens -= byteCount;
                    return;
                }

                var deficit = byteCount - _availableTokens;
                _availableTokens = 0;
                var waitSeconds = Math.Clamp(deficit / rate, 0.005, 1.0);
                delay = TimeSpan.FromSeconds(waitSeconds);
            }

            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }
}
