using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Caps the number of requests in flight. Maxio limits by concurrency (4 per site), not by rate.
/// </summary>
public sealed class MaxioRequestGate
{
    public const int MaxConcurrentRequests = 4;

    internal SemaphoreSlim Slots { get; } = new(MaxConcurrentRequests, MaxConcurrentRequests);
}

/// <summary>
/// Applies the concurrency cap and retries reads that fail for transient reasons.
/// Writes are never resent here; the caller reads back to learn what happened.
/// 429 is not retried: Maxio asks for a pause far longer than a shopper's request can wait.
/// </summary>
public class MaxioResilienceHandler : DelegatingHandler
{
    private static readonly TimeSpan[] RetryDelays = { TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1) };

    private readonly MaxioRequestGate _gate;

    public MaxioResilienceHandler(MaxioRequestGate gate)
    {
        _gate = gate;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var retries = request.Method == HttpMethod.Get ? RetryDelays.Length : 0;

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var response = await SendThroughGateAsync(request, cancellationToken);
                if (attempt >= retries || !IsTransient(response.StatusCode)) return response;
                response.Dispose();
            }
            catch (HttpRequestException) when (attempt < retries)
            {
            }

            await Task.Delay(RetryDelays[attempt], cancellationToken);
        }
    }

    private async Task<HttpResponseMessage> SendThroughGateAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await _gate.Slots.WaitAsync(cancellationToken);
        try
        {
            var response = await base.SendAsync(request, cancellationToken);
            // Hold the slot until the body has arrived, not just the headers.
            await response.Content.LoadIntoBufferAsync();
            return response;
        }
        finally
        {
            _gate.Slots.Release();
        }
    }

    private static bool IsTransient(HttpStatusCode status) => status is
        HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or
        HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
}
