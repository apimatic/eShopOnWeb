using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The Maxio Advanced Billing subscription capability: plan browsing, subscribing (find-or-create
/// customer + enrollment, idempotent per user+plan), and listing the caller's subscriptions.
/// </summary>
public interface IMaxioSubscriptionService
{
    /// <summary>Lists the plans offered by the configured product family (all pages).</summary>
    Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for <paramref name="userName"/> and enrolls them in
    /// <paramref name="planHandle"/>. Idempotent: a repeated call for the same user+plan returns
    /// the existing subscription instead of creating a second one.
    /// </summary>
    Task<SubscriptionDto> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>Lists the subscriptions belonging to the Maxio customer for <paramref name="userName"/>.</summary>
    Task<IReadOnlyList<SubscriptionDto>> ListMySubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}