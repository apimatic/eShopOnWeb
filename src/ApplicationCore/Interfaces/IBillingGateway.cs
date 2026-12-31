using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record.
/// </summary>
/// <remarks>
/// Reads throw <see cref="BillingUnavailableException"/> when no trustworthy answer could be had.
/// Writes are sent at most once and take no cancellation token, because abandoning one does not undo it.
/// They throw <see cref="BillingRejectedException"/> when the provider refused,
/// <see cref="BillingUnavailableException"/> when nothing was created, and
/// <see cref="BillingOutcomeUnknownException"/> when the provider may or may not have acted.
/// </remarks>
public interface IBillingGateway
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);
    Task<int?> FindCustomerIdAsync(string customerReference, CancellationToken cancellationToken);
    Task<int> CreateCustomerAsync(NewBillingCustomer customer);
    Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken);
    Task<BillingSubscription?> FindSubscriptionAsync(string subscriptionReference, CancellationToken cancellationToken);
    Task<BillingSubscription> CreateSubscriptionAsync(int customerId, BillingPlan plan, string subscriptionReference);
}
