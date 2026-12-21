using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Abstraction over the external subscription billing system (Maxio Advanced Billing).
/// Implementations must treat the billing system as the source of record for
/// customers, plans and subscriptions, and must be safe to call repeatedly with the
/// same inputs (idempotent lookups/creates keyed by reference values).
/// </summary>
public interface ISubscriptionBillingClient
{
    /// <summary>
    /// Lists the subscription plans available for purchase in the configured catalog.
    /// </summary>
    Task<IReadOnlyList<BillingPlanInfo>> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds a billing customer by its application-generated reference, or returns
    /// <c>null</c> when no customer with that reference exists.
    /// </summary>
    Task<BillingCustomerInfo?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the billing customer for the given seed, creating it when it does not
    /// exist yet. Must never create a second customer for the same reference, even
    /// under concurrent calls.
    /// </summary>
    Task<BillingCustomerInfo> EnsureCustomerAsync(BillingCustomerSeed customer, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds a subscription by its application-generated reference, or returns
    /// <c>null</c> when no subscription with that reference exists.
    /// </summary>
    Task<BillingSubscriptionInfo?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists all subscriptions (any state) belonging to the given billing customer id.
    /// </summary>
    Task<IReadOnlyList<BillingSubscriptionInfo>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Enrolls an existing billing customer on a plan. Implementations must converge on a
    /// single subscription for a given <see cref="BillingSubscriptionRequest.SubscriptionReference"/>,
    /// i.e. a duplicate creation attempt must surface the subscription that won the race
    /// instead of creating a second one.
    /// </summary>
    Task<BillingSubscriptionInfo> CreateSubscriptionAsync(BillingSubscriptionRequest request, CancellationToken cancellationToken = default);
}