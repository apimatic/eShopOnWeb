using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionBillingService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(
        BillingCustomerIdentity customer,
        CancellationToken cancellationToken = default);

    Task<SubscribeOutcome> SubscribeAsync(
        BillingCustomerIdentity customer,
        string? planHandle,
        int? planId,
        CancellationToken cancellationToken = default);
}

public sealed record SubscribeOutcome(SubscriptionDetails Subscription, bool Created);
