using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Maxio limits each site by concurrency (4 calls at a time), so queue requests on our side.
/// </summary>
public class MaxioConcurrencyHandler : DelegatingHandler
{
    private readonly MaxioRequestGate _gate;

    public MaxioConcurrencyHandler(MaxioRequestGate gate) => _gate = gate;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await _gate.Slots.WaitAsync(cancellationToken);
        try
        {
            var response = await base.SendAsync(request, cancellationToken);
            // Hold the slot until the body has arrived too.
            await response.Content.LoadIntoBufferAsync();
            return response;
        }
        finally
        {
            _gate.Slots.Release();
        }
    }
}

/// <summary>Application-wide state for calls to Maxio. Register as a singleton.</summary>
public class MaxioRequestGate
{
    public SemaphoreSlim Slots { get; } = new(4, 4);

    /// <summary>Cached collection method for invoiced (card-free) subscriptions on this site.</summary>
    public string? InvoiceCollectionMethod { get; set; }
}
