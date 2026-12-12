using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The Maxio site's invoicing architecture, read once per process (<c>Sites.ReadSite</c>) and used to pick a
/// <c>payment_collection_method</c> the site accepts for a subscription with no payment method on file:
/// Relationship Invoicing → <c>remittance</c>; statement-based → <c>invoice</c>.
/// Only a successful, non-null answer is cached: an unknown architecture is never guessed.
/// </summary>
public sealed class MaxioSiteProfile
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly ILogger<MaxioSiteProfile> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CollectionMethod? _noCardCollectionMethod;

    public MaxioSiteProfile(MaxioAdvancedBillingClient client, ILogger<MaxioSiteProfile> logger)
    {
        _client = client;
        _logger = logger;
    }

    /// <summary>
    /// The collection method to send when subscribing without a payment method.
    /// Throws <see cref="BillingException"/> (<see cref="BillingErrorKind.Misconfigured"/>) when the site does not
    /// report its architecture; SDK failures propagate to the caller's translation ladder.
    /// </summary>
    public async Task<CollectionMethod> NoCardCollectionMethodAsync(CancellationToken ct)
    {
        if (_noCardCollectionMethod is { } cached)
        {
            return cached;
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (_noCardCollectionMethod is { } raced)
            {
                return raced;
            }

            var site = (await _client.Sites.ReadSite(cancellationToken: ct)).Site;
            CollectionMethod? method = site.RelationshipInvoicingEnabled switch
            {
                true => CollectionMethod.Remittance,
                false => CollectionMethod.Invoice,
                null => null, // unknown is not "statement-based"
            };

            _logger.LogInformation(
                "Maxio site read: test={Test}, relationshipInvoicing={RelationshipInvoicing}, defaultCollection={DefaultCollection}; no-card subscriptions will use {Method}.",
                site.Test, site.RelationshipInvoicingEnabled, site.DefaultPaymentCollectionMethod, method?.Value ?? "(none: architecture unknown)");

            if (method is null)
            {
                throw new BillingException(BillingErrorKind.Misconfigured,
                    "The billing configuration is unavailable; please try again later.");
            }

            _noCardCollectionMethod = method;
            return method;
        }
        finally
        {
            _gate.Release();
        }
    }
}
