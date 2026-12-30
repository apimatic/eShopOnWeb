using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public interface IMaxioSiteProfile
{
    /// <summary>
    /// The payment collection method under which Maxio invoices the shopper instead of charging a stored card.
    /// eShopOnWeb captures no card details, so subscriptions are created with it; otherwise Maxio refuses a paid
    /// plan with "No payment method was on file for the $… balance".
    /// </summary>
    Task<CollectionMethod> GetInvoiceCollectionMethodAsync(CancellationToken ct);
}

/// <summary>
/// Reads the site's billing architecture once per process. The valid invoice-style collection method depends on
/// it (rules createSubscription.1/.6): <c>remittance</c> on Relationship Invoicing sites, <c>invoice</c> on
/// legacy statement-based sites.
/// </summary>
public sealed class MaxioSiteProfile : IMaxioSiteProfile
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly ILogger<MaxioSiteProfile> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CollectionMethod? _cached;

    public MaxioSiteProfile(MaxioAdvancedBillingClient client, ILogger<MaxioSiteProfile> logger)
    {
        _client = client;
        _logger = logger;
    }

    public async Task<CollectionMethod> GetInvoiceCollectionMethodAsync(CancellationToken ct)
    {
        if (_cached is { } known) return known;

        await _gate.WaitAsync(ct);
        try
        {
            if (_cached is { } again) return again;

            var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
            CollectionMethod method;
            if (site.RelationshipInvoicingEnabled == false)
            {
                method = CollectionMethod.Invoice;
            }
            else
            {
                if (site.RelationshipInvoicingEnabled is null)
                    _logger.LogWarning("Maxio site did not report relationship_invoicing_enabled; assuming Relationship Invoicing");
                method = CollectionMethod.Remittance;
            }

            _logger.LogInformation("Maxio site architecture: relationship invoicing {Enabled}; subscriptions use '{Method}' collection",
                site.RelationshipInvoicingEnabled, method);
            _cached = method;
            return method;
        }
        finally
        {
            _gate.Release();
        }
    }
}
