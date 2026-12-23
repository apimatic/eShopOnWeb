using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Bounds every HTTP attempt against Maxio with a timeout and repeats the attempts that are
/// safe to repeat:
/// <list type="bullet">
/// <item>reads (GET) after a network failure, a timeout or a 408/5xx answer;</item>
/// <item>any request after 429 Too Many Requests, which Maxio rejects before processing.</item>
/// </list>
/// Writes are otherwise never repeated here - an unanswered POST may have been applied. The
/// subscribe flow recovers from that through its unique references instead.
/// </summary>
public sealed class MaxioRetryHandler : DelegatingHandler
{
    private static readonly TimeSpan _maxDelay = TimeSpan.FromSeconds(10);

    private readonly IOptionsMonitor<MaxioOptions> _options;
    private readonly ILogger<MaxioRetryHandler> _logger;

    public MaxioRetryHandler(IOptionsMonitor<MaxioOptions> options, ILogger<MaxioRetryHandler> logger)
    {
        _options = options;
        _logger = logger;
    }

    /// <summary>First back-off delay; doubled on every further attempt.</summary>
    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromMilliseconds(250);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var options = _options.CurrentValue;
        var attemptTimeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
        var isRead = request.Method == HttpMethod.Get || request.Method == HttpMethod.Head;

        for (var attempt = 0; ; attempt++)
        {
            var canRetry = attempt < options.MaxRetries;
            TimeSpan? serverDelay = null;
            string reason;

            using (var attemptCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                attemptCancellation.CancelAfter(attemptTimeout);
                try
                {
                    var response = await base.SendAsync(request, attemptCancellation.Token);
                    try
                    {
                        // Buffer inside the attempt so the timeout also covers a stalled body.
                        await response.Content.LoadIntoBufferAsync().WaitAsync(attemptCancellation.Token);
                    }
                    catch
                    {
                        response.Dispose();
                        throw;
                    }

                    if (!canRetry || !IsRetryable(response.StatusCode, isRead))
                    {
                        return response;
                    }

                    reason = $"HTTP {(int)response.StatusCode}";
                    serverDelay = response.Headers.RetryAfter?.Delta
                        ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
                    response.Dispose();
                }
                catch (HttpRequestException ex) when (canRetry && isRead)
                {
                    reason = ex.Message;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    if (!canRetry || !isRead)
                    {
                        throw new TimeoutException($"Maxio did not answer within {attemptTimeout.TotalSeconds:0} seconds.");
                    }

                    reason = "timeout";
                }
            }

            var delay = ComputeDelay(attempt, serverDelay);
            _logger.LogWarning("Maxio request {Method} attempt {Attempt} failed ({Reason}); retrying in {DelayMs} ms.",
                request.Method, attempt + 1, reason, (int)delay.TotalMilliseconds);
            await Task.Delay(delay, cancellationToken);
        }
    }

    private static bool IsRetryable(HttpStatusCode statusCode, bool isRead)
    {
        return statusCode switch
        {
            HttpStatusCode.TooManyRequests => true,
            HttpStatusCode.RequestTimeout
                or HttpStatusCode.InternalServerError
                or HttpStatusCode.BadGateway
                or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.GatewayTimeout => isRead,
            _ => false
        };
    }

    private TimeSpan ComputeDelay(int attempt, TimeSpan? serverDelay)
    {
        var delay = serverDelay is { } requested && requested > TimeSpan.Zero
            ? requested
            : BaseDelay * Math.Pow(2, attempt) + TimeSpan.FromMilliseconds(Random.Shared.Next(0, (int)BaseDelay.TotalMilliseconds / 2 + 1));

        return delay > _maxDelay ? _maxDelay : delay;
    }
}
