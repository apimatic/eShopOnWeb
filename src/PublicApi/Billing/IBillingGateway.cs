using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The application's only door to Maxio. Every SDK exception is translated here into a
/// <see cref="BillingException"/> (or one of its subtypes); nothing SDK-specific leaks upward.
/// </summary>
public interface IBillingGateway
{
    /// <summary>Non-archived products of the configured product family, walked page by page up to a cap.</summary>
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);

    /// <summary>The Maxio customer id for a reference, or <c>null</c> when Maxio has no such customer.</summary>
    Task<int?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken);

    /// <summary>Creates a customer (never resent by the SDK). Throws <see cref="BillingOutcomeUnknownException"/> when the outcome is unknown.</summary>
    Task<int> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken);

    /// <summary>The subscription with this reference, or <c>null</c> when Maxio has none.</summary>
    Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken);

    /// <summary>Creates a subscription (never resent by the SDK). Throws <see cref="BillingOutcomeUnknownException"/> when the outcome is unknown.</summary>
    Task<BillingSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference, CancellationToken cancellationToken);

    /// <summary>The subscription with this id, or <c>null</c> when Maxio no longer has it.</summary>
    Task<BillingSubscription?> ReadSubscriptionAsync(int subscriptionId, CancellationToken cancellationToken);

    Task<IReadOnlyList<BillingSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken);
}
