using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Retries GET requests that failed for a passing reason. Writes are never replayed here, because a failed write may still
/// have been applied; and neither is 429, which Maxio wants answered with less traffic rather than more.
/// </summary>
internal class TransientReadRetryHandler : DelegatingHandler
{
    private static readonly TimeSpan[] _delays = { TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get)
        {
            return await base.SendAsync(request, cancellationToken);
        }

        for (var attempt = 0; ; attempt++)
        {
            var canRetry = attempt < _delays.Length;
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (!canRetry || !IsTransient(response.StatusCode))
                {
                    return response;
                }
                response.Dispose();
            }
            catch (HttpRequestException) when (canRetry)
            {
            }

            await Task.Delay(_delays[attempt], cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode statusCode) => statusCode is HttpStatusCode.InternalServerError
        or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
}
