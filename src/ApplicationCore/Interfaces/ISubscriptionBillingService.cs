using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionBillingService
{
    Task<SubscriptionPlanCatalog> GetPlansAsync(Guid correlationId, CancellationToken cancellationToken);

    Task<SubscribeResult> SubscribeAsync(
        string userId,
        string userName,
        string? email,
        string? requestedPlanHandle,
        Guid correlationId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionDetails>> GetMySubscriptionsAsync(
        string userId,
        Guid correlationId,
        CancellationToken cancellationToken);
}
