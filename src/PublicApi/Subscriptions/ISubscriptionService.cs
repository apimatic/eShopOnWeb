using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Input for a subscribe operation, derived from the authenticated caller.</summary>
public record SubscribeCommand(string UserId, string? UserName, string? Email, string ProductHandle);

/// <summary>
/// Subscription capabilities backed by Maxio Advanced Billing:
/// plan browsing, idempotent enrollment, and "my subscriptions" lookup.
/// </summary>
public interface ISubscriptionService
{
    /// <summary>Lists the subscription plans (products) of the configured Maxio product family.</summary>
    Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Ensures a Maxio customer exists for the eShopOnWeb user (keyed by the customer reference
    /// "eshoponweb-{userId}") and enrolls them in the requested plan. Idempotent: an already
    /// active subscription to the plan is returned instead of creating a duplicate.
    /// </summary>
    Task<SubscribeResultDto> SubscribeAsync(SubscribeCommand command, CancellationToken cancellationToken);

    /// <summary>Lists every subscription (any state) belonging to the eShopOnWeb user's Maxio customer.</summary>
    Task<IReadOnlyList<MySubscriptionDto>> GetMySubscriptionsAsync(string userId, CancellationToken cancellationToken);
}