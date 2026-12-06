using System.Net;
using System.Net.Http.Headers;
using Conduit.Core.Models;
using Conduit.Core.Utilities;

namespace Conduit.Core.Networking;

public sealed class UrlProber
{
    private readonly ConduitHttpClientProvider _httpClientProvider;
    private readonly TimeSpan _probeTimeout;

    public UrlProber(ConduitHttpClientProvider httpClientProvider, TimeSpan? probeTimeout = null)
    {
        _httpClientProvider = httpClientProvider;
        _probeTimeout = probeTimeout ?? TimeSpan.FromSeconds(20);
    }

    public async Task<DownloadProbeResult> ProbeAsync(
        string url,
        IReadOnlyDictionary<string, string>? customHeaders = null,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsedUri) ||
            (parsedUri.Scheme != Uri.UriSchemeHttp && parsedUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Only absolute http:// and https:// URLs are supported.", nameof(url));
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_probeTimeout);

        HttpResponseMessage? headResponse = null;
        try
        {
            using var headRequest = ConduitHttpClientProvider.CreateRequest(HttpMethod.Head, url, customHeaders);
            headResponse = await _httpClientProvider.Client
                .SendAsync(headRequest, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);

            if (headResponse.IsSuccessStatusCode)
            {
                var headLength = headResponse.Content.Headers.ContentLength;
                var headAcceptRanges = HasBytesAcceptRanges(headResponse);

                if (headLength is > 0 && headAcceptRanges)
                {
                    return BuildResult(url, headResponse, headLength, supportsRanges: true);
                }

                // HEAD omitted Content-Length or Accept-Ranges; probe with Range: bytes=0-0 to verify range support.
                var fallback = await TryRangeGetProbeAsync(url, customHeaders, timeoutCts.Token).ConfigureAwait(false);
                if (fallback is not null)
                {
                    return fallback;
                }

                return BuildResult(url, headResponse, headLength, headAcceptRanges);
            }

            if (ShouldFallbackToRangeGet(headResponse.StatusCode))
            {
                var fallback = await TryRangeGetProbeAsync(url, customHeaders, timeoutCts.Token).ConfigureAwait(false);
                if (fallback is not null)
                {
                    return fallback;
                }
            }

            headResponse.EnsureSuccessStatusCode();
            throw new HttpRequestException($"Probe failed with HTTP {(int)headResponse.StatusCode}.");
        }
        finally
        {
            headResponse?.Dispose();
        }
    }

    private async Task<DownloadProbeResult?> TryRangeGetProbeAsync(
        string url,
        IReadOnlyDictionary<string, string>? customHeaders,
        CancellationToken ct)
    {
        using var getRequest = ConduitHttpClientProvider.CreateRequest(HttpMethod.Get, url, customHeaders);
        getRequest.Headers.Range = new RangeHeaderValue(0, 0);

        using var response = await _httpClientProvider.Client
            .SendAsync(getRequest, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var totalBytes = response.Content.Headers.ContentRange?.Length;
            return BuildResult(url, response, totalBytes, supportsRanges: true);
        }

        if (response.IsSuccessStatusCode)
        {
            var totalBytes = response.Content.Headers.ContentLength;
            var supportsRanges = HasBytesAcceptRanges(response);
            return BuildResult(url, response, totalBytes, supportsRanges);
        }

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // Could be a 0-byte file; retry plain GET headers without Range.
            using var plainRequest = ConduitHttpClientProvider.CreateRequest(HttpMethod.Get, url, customHeaders);
            using var plainResponse = await _httpClientProvider.Client
                .SendAsync(plainRequest, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (plainResponse.IsSuccessStatusCode)
            {
                return BuildResult(
                    url,
                    plainResponse,
                    plainResponse.Content.Headers.ContentLength,
                    HasBytesAcceptRanges(plainResponse));
            }
        }

        return null;
    }

    private static DownloadProbeResult BuildResult(
        string requestedUrl,
        HttpResponseMessage response,
        long? totalBytes,
        bool supportsRanges)
    {
        var resolvedUri = response.RequestMessage?.RequestUri ?? new Uri(requestedUrl);
        var fileName = FileNameSanitizer.ResolveFileName(
            response.Content.Headers.ContentDisposition,
            resolvedUri);

        var etag = response.Headers.ETag?.ToString();
        var lastModified = response.Content.Headers.LastModified;
        var contentType = response.Content.Headers.ContentType?.MediaType;

        return new DownloadProbeResult(
            RequestedUrl: requestedUrl,
            ResolvedUrl: resolvedUri.ToString(),
            FileName: fileName,
            TotalBytes: totalBytes,
            SupportsRanges: supportsRanges,
            ETag: etag,
            LastModified: lastModified,
            ContentType: contentType);
    }

    private static bool HasBytesAcceptRanges(HttpResponseMessage response)
    {
        foreach (var value in response.Headers.AcceptRanges)
        {
            if (string.Equals(value, "bytes", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ShouldFallbackToRangeGet(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MethodNotAllowed
            or HttpStatusCode.Forbidden
            or HttpStatusCode.NotImplemented
            or HttpStatusCode.BadRequest;
}
