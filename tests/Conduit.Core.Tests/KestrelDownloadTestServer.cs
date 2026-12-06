using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Conduit.Core.Tests;

public sealed class KestrelDownloadTestServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly byte[] _payload;
    private readonly string _expectedSha256;

    private volatile string _etag = "\"conduit-v1\"";
    private byte[] _mutablePayload;
    private readonly ConcurrentDictionary<string, int> _failureCounters = new();

    public string BaseUrl { get; }
    public byte[] Payload => _payload;
    public string ExpectedSha256 => _expectedSha256;

    private KestrelDownloadTestServer(WebApplication app, string baseUrl, byte[] payload)
    {
        _app = app;
        BaseUrl = baseUrl;
        _payload = payload;
        _mutablePayload = payload;
        _expectedSha256 = Convert.ToHexString(SHA256.HashData(payload));
    }

    public void UpdateMutablePayload(byte[] newPayload, string newEtag)
    {
        _mutablePayload = newPayload;
        _etag = newEtag;
    }

    public static async Task<KestrelDownloadTestServer> StartAsync(int payloadSizeBytes = 16 * 1024 * 1024)
    {
        var payload = new byte[payloadSizeBytes];
        new Random(42_2026).NextBytes(payload);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
        });

        var app = builder.Build();
        KestrelDownloadTestServer? holder = null;

        // 1. Standard fast range-capable endpoint (16 MB)
        app.MapMethods("/fast.bin", ["HEAD", "GET"], async ctx =>
        {
            await holder!.ServeRangeFileAsync(ctx, holder._payload, etag: "\"fast-v1\"");
        });

        // 2. Work-stealing endpoint: requests whose Range start falls in the first 1 MB trickle very slowly,
        // while all stolen sub-ranges starting beyond 1 MB stream at full speed.
        app.MapMethods("/steal.bin", ["HEAD", "GET"], async ctx =>
        {
            await holder!.ServeRangeFileAsync(
                ctx,
                holder._payload,
                etag: "\"steal-v1\"",
                throttlePredicate: (start, _) => start < 1024 * 1024,
                throttleDelayPer64Kb: TimeSpan.FromMilliseconds(45));
        });

        // 3. Moderately throttled endpoint for reliable mid-flight pause/persist/resume testing
        app.MapMethods("/pausable.bin", ["HEAD", "GET"], async ctx =>
        {
            await holder!.ServeRangeFileAsync(
                ctx,
                holder._mutablePayload,
                etag: holder._etag,
                throttlePredicate: (_, _) => true,
                throttleDelayPer64Kb: TimeSpan.FromMilliseconds(4));
        });

        // 4. Non-range, unknown Content-Length (chunked) fallback endpoint
        app.MapMethods("/no-range-chunked.bin", ["HEAD", "GET"], async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "application/octet-stream";
            // Deliberately omit Accept-Ranges and Content-Length.
            if (HttpMethods.IsHead(ctx.Request.Method))
            {
                return;
            }

            const int chunkSize = 64 * 1024;
            var data = holder!._payload;
            for (var offset = 0; offset < data.Length; offset += chunkSize)
            {
                var count = Math.Min(chunkSize, data.Length - offset);
                await ctx.Response.Body.WriteAsync(data.AsMemory(offset, count), ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            }
        });

        // 5. Flaky endpoint: first 2 GET requests for range starting at offset 0 return HTTP 503,
        // and the 3rd request drops mid-stream after sending 128 KB; subsequent attempts succeed cleanly.
        app.MapMethods("/flaky.bin", ["HEAD", "GET"], async ctx =>
        {
            if (HttpMethods.IsGet(ctx.Request.Method) &&
                ctx.Request.Headers.TryGetValue("Range", out var rangeVal) &&
                rangeVal.ToString().StartsWith("bytes=0-", StringComparison.OrdinalIgnoreCase))
            {
                var count = holder!._failureCounters.AddOrUpdate("seg0", 1, (_, prev) => prev + 1);
                if (count <= 2)
                {
                    ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    ctx.Response.Headers.RetryAfter = "0";
                    return;
                }

                if (count == 3)
                {
                    await holder.ServeRangeFileAsync(
                        ctx,
                        holder._payload,
                        etag: "\"flaky-v1\"",
                        abortAfterBytes: 128 * 1024);
                    return;
                }
            }

            await holder!.ServeRangeFileAsync(ctx, holder._payload, etag: "\"flaky-v1\"");
        });

        // 6. HEAD returns 405 Method Not Allowed, GET returns UTF-8 Content-Disposition filename*
        app.MapMethods("/head-405", ["HEAD", "GET"], async ctx =>
        {
            if (HttpMethods.IsHead(ctx.Request.Method))
            {
                ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                return;
            }

            ctx.Response.Headers.ContentDisposition = "attachment; filename=\"fallback.bin\"; filename*=UTF-8''conduit%20release%20v1.bin";
            var smallPayload = holder!._payload.AsSpan(0, 2 * 1024 * 1024).ToArray();
            await holder.ServeRangeFileAsync(ctx, smallPayload, etag: "\"head405-v1\"");
        });

        await app.StartAsync();

        var server = app.Services.GetRequiredService<IServer>();
        var addresses = server.Features.Get<IServerAddressesFeature>()!.Addresses;
        var baseUrl = addresses.First();

        holder = new KestrelDownloadTestServer(app, baseUrl, payload);
        return holder;
    }

    private async Task ServeRangeFileAsync(
        HttpContext ctx,
        byte[] data,
        string etag,
        Func<long, long, bool>? throttlePredicate = null,
        TimeSpan? throttleDelayPer64Kb = null,
        long? abortAfterBytes = null)
    {
        ctx.Response.Headers.AcceptRanges = "bytes";
        ctx.Response.Headers.ETag = etag;
        ctx.Response.ContentType = "application/octet-stream";

        var totalLength = data.LongLength;

        if (HttpMethods.IsHead(ctx.Request.Method))
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentLength = totalLength;
            return;
        }

        long start = 0;
        long end = totalLength - 1;
        var isRange = false;

        if (ctx.Request.Headers.TryGetValue("Range", out var rangeHeader))
        {
            var raw = rangeHeader.ToString();
            if (raw.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            {
                var parts = raw["bytes=".Length..].Split('-');
                if (parts.Length == 2 && long.TryParse(parts[0], out var parsedStart))
                {
                    start = parsedStart;
                    end = long.TryParse(parts[1], out var parsedEnd)
                        ? Math.Min(parsedEnd, totalLength - 1)
                        : totalLength - 1;

                    if (start < 0 || start >= totalLength || end < start)
                    {
                        ctx.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                        ctx.Response.Headers.ContentRange = $"bytes */{totalLength}";
                        return;
                    }

                    isRange = true;
                }
            }
        }

        var lengthToSend = end - start + 1;
        ctx.Response.StatusCode = isRange ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
        ctx.Response.ContentLength = lengthToSend;
        if (isRange)
        {
            ctx.Response.Headers.ContentRange = $"bytes {start}-{end}/{totalLength}";
        }

        var shouldThrottle = throttlePredicate is not null && throttlePredicate(start, end);
        var delay = throttleDelayPer64Kb ?? TimeSpan.Zero;

        const int chunkSize = 64 * 1024;
        long sent = 0;
        while (sent < lengthToSend)
        {
            var remaining = lengthToSend - sent;
            var toWrite = (int)Math.Min(chunkSize, remaining);
            if (abortAfterBytes.HasValue && sent + toWrite > abortAfterBytes.Value)
            {
                toWrite = (int)Math.Max(0, abortAfterBytes.Value - sent);
            }

            if (toWrite > 0)
            {
                await ctx.Response.Body.WriteAsync(
                    data.AsMemory((int)(start + sent), toWrite),
                    ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                sent += toWrite;
            }

            if (abortAfterBytes.HasValue && sent >= abortAfterBytes.Value)
            {
                ctx.Abort();
                return;
            }

            if (shouldThrottle && delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, ctx.RequestAborted);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
