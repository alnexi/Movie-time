using System.Net;
using System.Net.Sockets;

namespace MovieTime.Core.Streaming;

public enum OnlineStreamError
{
    InvalidUrl, RestrictedAddress, Dns, Network, Timeout, Tls, Redirect, Authorization, NotFound,
    Throttled, Server, Http, Extractor, Dependency, Manifest, Unsupported, Protected, Storage, Playback
}

/// <summary>Only fixed messages are surfaced; never wrap exception text from an external source.</summary>
public sealed class OnlineStreamException(OnlineStreamError code) : Exception(Describe(code))
{
    public OnlineStreamError Code { get; } = code;

    public static OnlineStreamError FromStatus(HttpStatusCode status) => (int)status switch
    {
        401 or 403 or 410 or 451 => OnlineStreamError.Authorization,
        404 => OnlineStreamError.NotFound,
        429 => OnlineStreamError.Throttled,
        >= 500 => OnlineStreamError.Server,
        _ => OnlineStreamError.Http
    };

    public static OnlineStreamError FromNetwork(Exception exception)
    {
        for (Exception? current = exception; current != null; current = current.InnerException)
        {
            if (current is OnlineStreamException known) return known.Code;
            if (current is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } ||
                current is SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData })
                return OnlineStreamError.Dns;
            if (current is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } ||
                current is System.Security.Authentication.AuthenticationException)
                return OnlineStreamError.Tls;
        }
        return OnlineStreamError.Network;
    }

    public static string Describe(OnlineStreamError code) => code switch
    {
        OnlineStreamError.InvalidUrl => "Enter a public HTTP or HTTPS video link without embedded credentials or a custom port.",
        OnlineStreamError.RestrictedAddress => "River blocked a non-public network destination.",
        OnlineStreamError.Dns => "River could not find this server. Check the address and your connection.",
        OnlineStreamError.Network => "The connection was interrupted. Check your connection and try again.",
        OnlineStreamError.Timeout => "The source did not respond in time. Try again when your connection is stable.",
        OnlineStreamError.Tls => "River could not establish a trusted secure connection.",
        OnlineStreamError.Redirect => "The source redirected too many times or to an unsupported destination.",
        OnlineStreamError.Authorization => "The link may have expired, been restricted, or require sign-in. Try a fresh link or use the original authorized player.",
        OnlineStreamError.NotFound => "This media was not found. It may have been moved or removed.",
        OnlineStreamError.Throttled => "The site is rate limiting requests. Wait before trying again.",
        OnlineStreamError.Server => "The media server is temporarily unavailable.",
        OnlineStreamError.Http => "The server did not return a usable media response.",
        OnlineStreamError.Extractor => "River could not discover a playable public stream. Try opening the original website.",
        OnlineStreamError.Dependency => "The verified website extractor is unavailable. Direct media links still work.",
        OnlineStreamError.Manifest => "The media playlist is invalid, too large, or unsupported.",
        OnlineStreamError.Unsupported => "This source is not supported by River’s native player. Try the original website.",
        OnlineStreamError.Protected => "This source requires its own authorized player. River does not bypass protected playback.",
        OnlineStreamError.Storage => "River could not save the video to the selected location. Check free space and permissions.",
        _ => "River could not start or continue playback. Try a fresh link or the original website."
    };
}
