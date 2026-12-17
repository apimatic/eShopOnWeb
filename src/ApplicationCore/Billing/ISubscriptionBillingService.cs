using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Threading;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public interface ISubscriptionBillingService
{
    Task<PlanCatalogResult> GetPlansAsync(CancellationToken cancellationToken);

    Task<SubscribeResult> SubscribeAsync(string userIdentity, string planHandle, CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionDetails>> GetMySubscriptionsAsync(string userIdentity, CancellationToken cancellationToken);
}

