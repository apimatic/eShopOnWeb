using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Port to the recurring-billing system of record. Every member throws
/// <see cref="Exceptions.BillingProviderException"/> for a definite failure; the subscription create additionally
/// throws <see cref="Exceptions.BillingOutcomeUnknownException"/> when its outcome cannot be established.
/// </summary>
public interface ISubscriptionBillingGateway
{
    /// <summary>Lists the non-archived plans of the configured product family (bounded paging).</summary>
    Task<SubscriptionPlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>The provider customer id holding <paramref name="reference"/>, or null when there is none.</summary>
    Task<int?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken);

    /// <summary>
    /// Returns the provider customer for <see cref="BillingCustomerProfile.Reference"/>, creating it when absent.
    /// Safe to repeat: the provider allows one customer per reference.
    /// </summary>
    Task<int> EnsureCustomerAsync(BillingCustomerProfile profile, CancellationToken cancellationToken);

    /// <summary>
    /// Creates a subscription. Sent at most once; an ambiguous outcome is settled by looking the subscription up by
    /// <paramref name="subscriptionReference"/> before this method returns or throws.
    /// </summary>
    Task<BillingSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string subscriptionReference,
        CancellationToken cancellationToken);

    /// <summary>The subscription carrying <paramref name="subscriptionReference"/>, or null when the provider has none.</summary>
    Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string subscriptionReference, CancellationToken cancellationToken);

    Task<BillingSubscription> ReadSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken);

    Task<IReadOnlyList<BillingSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken);
}
