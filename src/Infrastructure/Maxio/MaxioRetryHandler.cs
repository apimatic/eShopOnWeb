using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Retries transient failures. Only reads are retried after a failure whose outcome is unknown; writes are retried
/// only when throttled (429), where Maxio did not process the request.
/// </summary>
public class MaxioRetryHandler : DelegatingHandler
{
    private const int MaxAttempts = 3;
    private static readonly TimeSpan _readAttemptTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _baseDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan _maxDelay = TimeSpan.FromSeconds(5);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var isRead = request.Method == HttpMethod.Get;

        for (var attempt = 1; ; attempt++)
        {
            var isLastAttempt = attempt == MaxAttempts;
            var delay = _baseDelay * Math.Pow(2, attempt - 1) * (1 + Random.Shared.NextDouble());

            using var attemptTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (isRead) attemptTimeout.CancelAfter(_readAttemptTimeout);

            try
            {
                var response = await base.SendAsync(request, attemptTimeout.Token);

                var isTransient = response.StatusCode == HttpStatusCode.TooManyRequests || (isRead && (int)response.StatusCode >= 500);
                if (!isTransient || isLastAttempt) return response;

                var retryAfter = response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow);
                if (retryAfter > _maxDelay) return response;
                if (retryAfter > delay) delay = retryAfter.Value;

                response.Dispose();
            }
            catch (Exception ex) when (isRead && !isLastAttempt && !cancellationToken.IsCancellationRequested
                && ex is HttpRequestException or OperationCanceledException)
            {
                // Fall through to the delay and try again.
            }

            await Task.Delay(delay, cancellationToken);
        }
    }
}
