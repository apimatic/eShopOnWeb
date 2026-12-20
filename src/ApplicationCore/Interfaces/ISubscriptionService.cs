using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Subscription use cases. The caller's identity is passed explicitly; no
/// ambient HttpContext is used here.
/// </summary>
public interface ISubscriptionService
{
    Task<IReadOnlyList<MaxioPlan>> GetPlansAsync(CancellationToken cancellationToken = default);

    Task<SubscriptionResult> SubscribeAsync(string userId, string userEmail, string planHandle, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken = default);
}
