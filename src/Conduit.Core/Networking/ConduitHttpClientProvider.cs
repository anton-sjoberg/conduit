using System.Net;

namespace Conduit.Core.Networking;

public sealed class ConduitHttpClientProvider : IDisposable
{
    private readonly SocketsHttpHandler? _ownedHandler;
    private readonly HttpClient _httpClient;
    private bool _disposed;

    public ConduitHttpClientProvider(HttpMessageHandler? customHandler = null)
    {
        if (customHandler is null)
        {
            _ownedHandler = new SocketsHttpHandler
            {
                MaxConnectionsPerServer = 32,
                AutomaticDecompression = DecompressionMethods.None,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                AllowAutoRedirect = true,
                ConnectTimeout = TimeSpan.FromSeconds(15),
                EnableMultipleHttp2Connections = true,
                EnableMultipleHttp3Connections = true
            };
            _httpClient = new HttpClient(_ownedHandler, disposeHandler: false);
        }
        else
        {
            _httpClient = new HttpClient(customHandler, disposeHandler: false);
        }

        _httpClient.Timeout = Timeout.InfiniteTimeSpan;
        _httpClient.DefaultRequestVersion = HttpVersion.Version30;
        _httpClient.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Conduit/1.0");
    }

    public HttpClient Client => _httpClient;

    public static HttpRequestMessage CreateRequest(
        HttpMethod method,
        string url,
        IReadOnlyDictionary<string, string>? customHeaders = null)
    {
        var request = new HttpRequestMessage(method, url)
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };

        if (customHeaders is not null)
        {
            foreach (var (key, value) in customHeaders)
            {
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                if (string.Equals(key, "User-Agent", StringComparison.OrdinalIgnoreCase))
                {
                    request.Headers.Remove("User-Agent");
                }

                request.Headers.TryAddWithoutValidation(key.Trim(), value);
            }
        }

        return request;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _httpClient.Dispose();
        _ownedHandler?.Dispose();
    }
}
