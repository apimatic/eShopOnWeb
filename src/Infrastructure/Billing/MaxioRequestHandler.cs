using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Caps in-flight requests, since Maxio limits concurrency rather than request rate.
/// Registered as a singleton because message handlers are recycled.
/// </summary>
public class MaxioConcurrencyLimiter
{
    // Maxio serves at most four concurrent calls per site; anything beyond that is queued or answered with a 429.
    public const int MAX_CONCURRENT_REQUESTS = 4;

    public SemaphoreSlim Slots { get; } = new(MAX_CONCURRENT_REQUESTS, MAX_CONCURRENT_REQUESTS);
}

/// <summary>
/// Applies the concurrency cap and retries failed reads. Writes are never repeated here because their outcome may be
/// unknown, and 429 is not retried because Maxio asks callers to back off for minutes.
/// </summary>
public class MaxioRequestHandler : DelegatingHandler
{
    private const int MAX_READ_ATTEMPTS = 3;
    private static readonly TimeSpan _baseDelay = TimeSpan.FromMilliseconds(250);

    private readonly MaxioConcurrencyLimiter _limiter;

    public MaxioRequestHandler(MaxioConcurrencyLimiter limiter)
    {
        _limiter = limiter;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var maxAttempts = request.Method == HttpMethod.Get ? MAX_READ_ATTEMPTS : 1;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var response = await SendWithinLimitAsync(request, cancellationToken);
                if (attempt == maxAttempts || !IsTransient(response.StatusCode))
                {
                    return response;
                }

                response.Dispose();
            }
            catch (HttpRequestException) when (attempt < maxAttempts)
            {
                // Fall through to the delay and try again.
            }

            await Task.Delay(_baseDelay * Math.Pow(2, attempt - 1) * (0.5 + Random.Shared.NextDouble()), cancellationToken);
        }
    }

    private async Task<HttpResponseMessage> SendWithinLimitAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await _limiter.Slots.WaitAsync(cancellationToken);
        try
        {
            return await base.SendAsync(request, cancellationToken);
        }
        finally
        {
            _limiter.Slots.Release();
        }
    }

    private static bool IsTransient(HttpStatusCode statusCode) =>
        statusCode == HttpStatusCode.RequestTimeout || (int)statusCode >= 500;
}
