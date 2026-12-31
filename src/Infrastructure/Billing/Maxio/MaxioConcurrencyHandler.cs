using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Maxio limits each site by concurrency rather than by rate: at most four calls in flight.
/// The limiter is shared by all handler instances of this process.
/// </summary>
public sealed class MaxioConcurrencyLimiter
{
    public const int MaxConcurrentCalls = 4;

    public SemaphoreSlim Slots { get; } = new(MaxConcurrentCalls, MaxConcurrentCalls);
}

public class MaxioConcurrencyHandler : DelegatingHandler
{
    private readonly MaxioConcurrencyLimiter _limiter;

    public MaxioConcurrencyHandler(MaxioConcurrencyLimiter limiter)
    {
        _limiter = limiter;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        await _limiter.Slots.WaitAsync(cancellationToken);
        try
        {
            var response = await base.SendAsync(request, cancellationToken);
            await response.Content.LoadIntoBufferAsync();
            return response;
        }
        finally
        {
            _limiter.Slots.Release();
        }
    }
}
