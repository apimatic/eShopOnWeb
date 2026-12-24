using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<SubscriptionPlanList> GetPlansAsync(CancellationToken cancellationToken);

    Task<SubscribeResult> SubscribeAsync(
        string userId,
        string email,
        string? planHandle,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionView>> GetSubscriptionsAsync(
        string userId,
        CancellationToken cancellationToken);
}