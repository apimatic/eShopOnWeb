using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Maxio limits concurrency, not request rate: at most four calls in flight per site. This keeps one
/// application instance within that limit.
/// </summary>
internal class MaxioConcurrencyHandler : DelegatingHandler
{
    private static readonly SemaphoreSlim Slots = new(4, 4);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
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
