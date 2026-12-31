using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Retries reads that hit a network or server error. Writes are never retried here, because their
/// outcome has to be checked first. Nor is 429, since Maxio asks callers to back off for minutes.
/// </summary>
internal class MaxioReadRetryHandler : DelegatingHandler
{
    private const int MaxRetries = 2;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        for (var retry = 0; ; retry++)
        {
            var canRetry = request.Method == HttpMethod.Get && retry < MaxRetries;
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (!canRetry || (int)response.StatusCode < 500)
                {
                    return response;
                }

                response.Dispose();
            }
            catch (HttpRequestException) when (canRetry)
            {
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200 * (1 << retry)), cancellationToken);
        }
    }
}
