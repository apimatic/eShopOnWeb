using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface IMaxioBillingService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    Task<SubscriptionChangeResult> SubscribeAsync(
        BillingUser user,
        string? productHandle,
        int? productId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SubscriptionDetails>> GetMySubscriptionsAsync(
        string userReference,
        CancellationToken cancellationToken = default);
}
