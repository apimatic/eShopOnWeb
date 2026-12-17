using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionBillingService
{
    Task<SubscriptionPlanCatalogResult> GetPlansAsync(Guid correlationId, CancellationToken cancellationToken);

    Task<SubscriptionSummaryResult> SubscribeAsync(
        string userId,
        string email,
        string userName,
        string planHandle,
        Guid correlationId,
        CancellationToken cancellationToken);

    Task<SubscriptionListResult> GetMySubscriptionsAsync(
        string userId,
        Guid correlationId,
        CancellationToken cancellationToken);
}
