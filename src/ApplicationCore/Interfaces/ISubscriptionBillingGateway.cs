using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// The recurring-billing system of record. Implementations throw
/// <see cref="Exceptions.BillingRequestRejectedException"/>, <see cref="Exceptions.BillingReferenceTakenException"/>
/// or <see cref="Exceptions.BillingProviderException"/>.
/// </summary>
public interface ISubscriptionBillingGateway
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default);
    Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default);
    Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PlanSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default);
    Task<PlanSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default);
    Task<PlanSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default);
}
