using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace MovieTime.Core.Streaming;

/// <summary>Bounded, cookie-free transport. Public destination approval occurs on each new socket, not a DNS preflight.</summary>
public sealed class OnlineHttpTransport : IDisposable
{
    private readonly HttpClient _client;

    public OnlineHttpTransport(HttpMessageHandler? handler = null)
    {
        _client = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 6,
            MaxResponseHeadersLength = 32,
            ConnectCallback = ConnectPublicAsync
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task<(Uri Uri, HttpResponseMessage Response)> SendAsync(
        Uri uri, HttpMethod method, bool prefix, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        for (var redirects = 0; redirects <= 5; redirects++)
        {
            if (!OnlineAddressPolicy.IsWebAddress(uri))
                throw new OnlineStreamException(OnlineStreamError.RestrictedAddress);
            using var request = new HttpRequestMessage(method, uri);
            if (prefix) request.Headers.Range = new RangeHeaderValue(0, 4095);
            HttpResponseMessage response;
            try
            {
                response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new OnlineStreamException(OnlineStreamError.Timeout);
            }
            catch (HttpRequestException ex)
            {
                throw new OnlineStreamException(OnlineStreamException.FromNetwork(ex));
            }
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))
                return (uri, response);
            using (response)
            {
                var location = response.Headers.Location;
                if (location == null || !Uri.TryCreate(uri, location, out var next) ||
                    (uri.Scheme == "https" && next.Scheme != "https"))
                    throw new OnlineStreamException(OnlineStreamError.Redirect);
                uri = next;
            }
        }
        throw new OnlineStreamException(OnlineStreamError.Redirect);
    }

    private static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var addresses = await OnlineAddressPolicy.ResolvePublicAsync(context.DnsEndPoint.Host, token).ConfigureAwait(false);
        // Keep the original HTTP host and TLS SNI but connect only to one of the checked addresses.
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public void Dispose() => _client.Dispose();
}
