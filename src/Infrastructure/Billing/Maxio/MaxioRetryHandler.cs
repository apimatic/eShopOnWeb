using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Retries reads after transient failures. Writes are never repeated here: their outcome may be unknown, and
/// deciding whether they were applied is up to the caller.
/// </summary>
public class MaxioRetryHandler : DelegatingHandler
{
    private const int MAX_ATTEMPTS = 3;
    private static readonly TimeSpan _maxDelay = TimeSpan.FromSeconds(5);

    private readonly ILogger<MaxioRetryHandler> _logger;

    public MaxioRetryHandler(ILogger<MaxioRetryHandler> logger)
    {
        _logger = logger;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var isLastAttempt = attempt == MAX_ATTEMPTS || request.Method != HttpMethod.Get;
            var delay = TimeSpan.FromMilliseconds(250 * Math.Pow(2, attempt - 1) + Random.Shared.Next(100));
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (isLastAttempt || !IsTransient(response.StatusCode))
                {
                    return response;
                }

                delay = response.Headers.RetryAfter?.Delta ?? delay;
                _logger.LogWarning("Maxio answered a read with {StatusCode}; attempt {Attempt}", (int)response.StatusCode, attempt);
                response.Dispose();
            }
            catch (HttpRequestException ex) when (!isLastAttempt)
            {
                _logger.LogWarning(ex, "Could not reach Maxio; attempt {Attempt}", attempt);
            }

            await Task.Delay(delay < _maxDelay ? delay : _maxDelay, cancellationToken);
        }
    }

    internal static bool IsTransient(HttpStatusCode statusCode)
        => statusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout || (int)statusCode >= 500;
}
