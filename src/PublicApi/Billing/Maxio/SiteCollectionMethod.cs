using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing.Maxio;

/// <summary>
/// The payment collection method new subscriptions are created with. The store captures no payment
/// method, so subscriptions are invoice-billed. The method is the invoice-style method the site's
/// architecture allows: <c>remittance</c> on Relationship Invoicing sites, <c>invoice</c> on
/// statement-based sites. Read once from Maxio and cached for the process lifetime, success only.
/// Registered as a singleton.
/// </summary>
public sealed class SiteCollectionMethod
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly ILogger<SiteCollectionMethod> _logger;
    private readonly SemaphoreSlim _fetch = new(1, 1);
    private volatile CollectionMethod? _cached;

    public SiteCollectionMethod(MaxioAdvancedBillingClient client, ILogger<SiteCollectionMethod> logger)
    {
        _client = client;
        _logger = logger;
    }

    /// <summary>
    /// Returns the collection method, or throws. SDK failures propagate to the caller's translation boundary;
    /// an unknown architecture fails closed with <see cref="BillingFailureKind.Unavailable"/>. Neither is cached.
    /// </summary>
    public async Task<CollectionMethod> GetAsync(CancellationToken cancellationToken)
    {
        if (_cached is { } known)
            return known;

        await _fetch.WaitAsync(cancellationToken);
        try
        {
            if (_cached is { } fetched)
                return fetched;

            var response = await _client.Sites.ReadSite(cancellationToken: cancellationToken);
            var relationshipInvoicing = response.Site.RelationshipInvoicingEnabled;
            if (relationshipInvoicing is null)
            {
                // A missing flag is unknown, not false: never guess a method the site might refuse.
                _logger.LogError("Maxio site did not report relationship_invoicing_enabled; subscriptions cannot be created until it does.");
                throw new BillingException(BillingFailureKind.Unavailable, "Subscriptions are temporarily unavailable.");
            }

            var method = relationshipInvoicing.Value ? CollectionMethod.Remittance : CollectionMethod.Invoice;
            _logger.LogInformation("Maxio site architecture: {Architecture}; subscriptions use '{CollectionMethod}' collection.",
                relationshipInvoicing.Value ? "Relationship Invoicing" : "statement-based", method.Value);
            _cached = method;
            return method;
        }
        finally
        {
            _fetch.Release();
        }
    }
}
