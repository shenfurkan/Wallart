using System.Net.Http;

namespace WallArt;

/// <summary>
/// Final guard in the HttpClient pipeline: any non-HTTPS request is rejected
/// before it can leave the process. Providers also validate their own URLs.
/// </summary>
internal sealed class HttpsEnforcingHandler : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri?.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException(
                $"Security: HTTP request blocked — only HTTPS is allowed. URL: {request.RequestUri}");
        }

        return base.SendAsync(request, cancellationToken);
    }
}
