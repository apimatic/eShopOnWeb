using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Retries reads that failed for a passing reason. Writes are never repeated here: their outcome may be unknown,
/// and it is up to the caller to find out what happened. Neither is 429, because Maxio asks clients to back off
/// for minutes, which is longer than a shopper's request can wait.
/// </summary>
public class TransientReadRetryHandler : DelegatingHandler
{
    private const int MaxAttempts = 3;
    private static readonly TimeSpan BaseDelay = TimeSpan.FromMilliseconds(200);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get)
        {
            return await base.SendAsync(request, cancellationToken);
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (attempt == MaxAttempts || !IsTransient(response.StatusCode))
                {
                    return response;
                }
                response.Dispose();
            }
            catch (HttpRequestException) when (attempt < MaxAttempts)
            {
            }

            await Task.Delay(BaseDelay * attempt, cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.RequestTimeout || (int)statusCode >= 500;
}
