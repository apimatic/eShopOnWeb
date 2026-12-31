using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Access to the billing system of record. Failures surface as <see cref="Exceptions.BillingException"/>.
/// </summary>
public interface IBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);

    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken);

    Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken);

    Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken cancellationToken);

    Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken);

    /// <param name="reference">Must be unique; the billing system refuses a reference already in use.</param>
    Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, SubscriptionPlan plan, string reference,
        CancellationToken cancellationToken);
}
