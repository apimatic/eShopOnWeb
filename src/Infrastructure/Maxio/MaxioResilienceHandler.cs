using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Keeps within Maxio's limit of four concurrent calls per site, and retries reads that fail transiently.
/// Writes are never retried here: the caller has to establish whether they were applied.
/// </summary>
public class MaxioResilienceHandler : DelegatingHandler
{
    private const int MAX_ATTEMPTS = 3;
    private static readonly TimeSpan _longestWait = TimeSpan.FromSeconds(5);
    private static readonly SemaphoreSlim _concurrency = new(4, 4);

    private readonly TimeSpan _baseDelay;

    public MaxioResilienceHandler() : this(TimeSpan.FromMilliseconds(500))
    {
    }

    public MaxioResilienceHandler(TimeSpan baseDelay)
    {
        _baseDelay = baseDelay;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var mayRetry = request.Method == HttpMethod.Get && attempt < MAX_ATTEMPTS;
            var delay = _baseDelay * attempt;

            await _concurrency.WaitAsync(cancellationToken);
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (!mayRetry || !IsTransient(response.StatusCode)) return response;

                var retryAfter = response.Headers.RetryAfter?.Delta;
                if (retryAfter > _longestWait) return response;
                delay = retryAfter ?? delay;
                response.Dispose();
            }
            catch (HttpRequestException) when (mayRetry)
            {
                // Retried below.
            }
            finally
            {
                _concurrency.Release();
            }

            await Task.Delay(delay, cancellationToken);
        }
    }

    private static bool IsTransient(HttpStatusCode status) => status is
        HttpStatusCode.TooManyRequests or
        HttpStatusCode.InternalServerError or
        HttpStatusCode.BadGateway or
        HttpStatusCode.ServiceUnavailable or
        HttpStatusCode.GatewayTimeout;
}
