using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Maxio limits concurrency rather than request rate: beyond four calls in flight per site it queues
/// and eventually answers 429. Queue here instead, so a burst of shoppers does not trip that.
/// </summary>
internal class MaxioConcurrencyHandler : DelegatingHandler
{
    private const int MaxConcurrentCalls = 4;

    // Static because IHttpClientFactory recreates handlers, while the limit is process-wide.
    private static readonly SemaphoreSlim Slots = new(MaxConcurrentCalls, MaxConcurrentCalls);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Slots.WaitAsync(cancellationToken);
        try
        {
            return await base.SendAsync(request, cancellationToken);
        }
        finally
        {
            Slots.Release();
        }
    }
}
