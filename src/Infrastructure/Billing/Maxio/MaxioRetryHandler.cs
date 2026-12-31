using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Retries reads that failed transiently. Writes are not repeated here, because the failed attempt may have taken effect;
/// <see cref="MaxioSubscriptionBillingService"/> reconciles those.
/// </summary>
internal class MaxioRetryHandler : DelegatingHandler
{
    private static readonly TimeSpan[] _delays = { TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1) };
    private static readonly TimeSpan _maxDelay = TimeSpan.FromSeconds(5);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get)
        {
            return await base.SendAsync(request, cancellationToken);
        }

        for (var attempt = 0; ; attempt++)
        {
            var isLastAttempt = attempt == _delays.Length;
            TimeSpan? retryAfter = null;
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (isLastAttempt || !IsTransient(response.StatusCode))
                {
                    return response;
                }

                retryAfter = response.Headers.RetryAfter?.Delta;
                response.Dispose();
            }
            catch (HttpRequestException) when (!isLastAttempt)
            {
            }

            var delay = retryAfter ?? _delays[attempt];
            await Task.Delay(delay < _maxDelay ? delay : _maxDelay, cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode statusCode) => statusCode is HttpStatusCode.TooManyRequests || (int)statusCode >= 500;
}
