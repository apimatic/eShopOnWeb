using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IMaxioBillingService
{
    Task<IReadOnlyList<SubscriptionPlanModel>> GetPlansAsync(CancellationToken cancellationToken = default);
    Task<SubscribeOutcome> SubscribeAsync(BillingUser user, SubscriptionPurchaseRequest request, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SubscriptionSummary>> GetMySubscriptionsAsync(BillingUser user, CancellationToken cancellationToken = default);
}
