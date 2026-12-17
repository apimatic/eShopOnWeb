using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    Task<SubscribeResult> SubscribeAsync(
        string userName,
        string email,
        string productHandle,
        string? productPricePointHandle = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<UserSubscription>> GetMySubscriptionsAsync(
        string userName,
        CancellationToken cancellationToken = default);
}
