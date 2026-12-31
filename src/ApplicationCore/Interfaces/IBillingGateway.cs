using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The billing system of record. Failures are reported as <see cref="Exceptions.BillingException"/>.
/// </summary>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);
    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default);
    Task<BillingCustomer> CreateCustomerAsync(Shopper shopper, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default);
    Task<ShopperSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default);
    Task<ShopperSubscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken = default);
}
