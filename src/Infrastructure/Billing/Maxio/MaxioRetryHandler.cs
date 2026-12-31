using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Retries reads on transient failures. Writes are never repeated here, as their outcome is unknown, and
/// neither is 429: Maxio asks clients to back off for minutes, so that is left to the caller.
/// </summary>
public class MaxioRetryHandler : DelegatingHandler
{
    private const int MaxAttempts = 3;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var canRetry = request.Method == HttpMethod.Get && attempt < MaxAttempts;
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

            await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt + Random.Shared.Next(100)), cancellationToken);
        }
    }
}
