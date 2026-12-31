using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing provider. Every failure surfaces as <see cref="BillingException"/>. Look-ups return null only
/// when the provider positively answered "not found". Writes are sent at most once, bound their own duration
/// and take no cancellation token, so that a caller who disconnects cannot cut one off half way.
/// </summary>
public interface IBillingGateway
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken);
    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken);
    Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken);
    Task<ShopperSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken);
    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer);
    Task<ShopperSubscription> CreateSubscriptionAsync(int customerId, string planHandle, string reference);
}
