using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Retries transient failures. Reads are retried on connection errors, 429 and 5xx. Writes are retried only on 429,
/// where the request is known not to have been processed; other write failures are ambiguous and are reconciled
/// by <see cref="MaxioSubscriptionBillingService"/>.
/// </summary>
internal class MaxioRetryHandler : DelegatingHandler
{
    private const int MaxAttempts = 3;
    private static readonly TimeSpan BaseDelay = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(5);

    private readonly ILogger<MaxioRetryHandler> _logger;

    public MaxioRetryHandler(ILogger<MaxioRetryHandler> logger)
    {
        _logger = logger;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var delay = BaseDelay * Math.Pow(2, attempt - 1);
            string failure;
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                var retryable = response.StatusCode == HttpStatusCode.TooManyRequests
                    || (request.Method == HttpMethod.Get && (int)response.StatusCode >= 500);
                if (!retryable || attempt == MaxAttempts)
                {
                    return response;
                }

                var retryAfter = response.Headers.RetryAfter;
                delay = retryAfter?.Delta ?? (retryAfter?.Date - DateTimeOffset.UtcNow) ?? delay;
                if (delay > MaxDelay)
                {
                    // Not worth holding the shopper's request open for; let the caller fail fast.
                    return response;
                }
                failure = $"status {(int)response.StatusCode}";
                response.Dispose();
            }
            catch (HttpRequestException ex) when (request.Method == HttpMethod.Get && attempt < MaxAttempts)
            {
                failure = ex.Message;
            }

            _logger.LogWarning("Maxio {Method} {Path} failed with {Failure}; retrying (attempt {Attempt} of {MaxAttempts}).",
                request.Method, request.RequestUri!.AbsolutePath, failure, attempt, MaxAttempts);
            await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.Zero, cancellationToken);
        }
    }
}
