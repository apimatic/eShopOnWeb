using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The external billing system. Failures surface as <see cref="Exceptions.BillingException"/>. The two writes take
/// no cancellation token on purpose: once sent, a write is followed through to a known outcome.
/// </summary>
public interface IBillingGateway
{
    Task<BillingPlanList> ListPlansAsync(CancellationToken cancellationToken = default);

    /// <returns>The customer's id, or null when the billing system has no such customer.</returns>
    Task<int?> FindCustomerIdAsync(string customerReference, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default);

    Task<BillingSubscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken cancellationToken = default);

    Task<int> CreateCustomerAsync(NewBillingCustomer customer);

    Task<BillingSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string subscriptionReference);
}
