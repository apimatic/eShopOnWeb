using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionBillingService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default);

    Task<SubscribeOutcome> SubscribeAsync(
        BillingCustomerProfile customer,
        string? planHandle,
        long? planId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BillingSubscription>> GetSubscriptionsAsync(
        string customerReference,
        CancellationToken cancellationToken = default);
}
