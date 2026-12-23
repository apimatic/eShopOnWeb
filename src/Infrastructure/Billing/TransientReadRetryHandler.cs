using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Retries reads that failed for a transient reason. Writes are not retried here, as their outcome has to be checked
/// first. Neither is 429, because Maxio asks clients to back off for minutes.
/// </summary>
public class TransientReadRetryHandler : DelegatingHandler
{
    private static readonly TimeSpan[] _delays = { TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var canRetry = request.Method == HttpMethod.Get && attempt < _delays.Length;
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (!canRetry || response.StatusCode < HttpStatusCode.InternalServerError)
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
}
