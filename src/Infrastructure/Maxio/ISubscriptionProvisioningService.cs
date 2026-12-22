using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Orchestrates the eShopOnWeb subscription flow against Maxio:
/// ensures an idempotent customer mapping, enrolls the user in a plan, and reads their subscriptions back.
/// </summary>
public interface ISubscriptionProvisioningService
{
    /// <summary>
    /// Lists the subscribable plans (products) of the configured product family.
    /// </summary>
    Task<IReadOnlyList<MaxioPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ensures a Maxio customer exists for the eShopOnWeb user, then subscribes them to the plan
    /// identified by its handle. The operation is idempotent: repeated calls for the same user and
    /// plan return the same subscription instead of creating duplicates.
    /// </summary>
    /// <exception cref="MaxioPlanNotFoundException">The plan handle does not exist in the configured product family.</exception>
    /// <exception cref="Microsoft.eShopWeb.Infrastructure.Identity.UserNotFoundException">No eShopOnWeb user matches the given user name.</exception>
    Task<MaxioSubscription> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns all subscriptions belonging to the eShopOnWeb user (empty when the user has no Maxio customer yet).
    /// </summary>
    /// <exception cref="Microsoft.eShopWeb.Infrastructure.Identity.UserNotFoundException">No eShopOnWeb user matches the given user name.</exception>
    Task<IReadOnlyList<MaxioSubscription>> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default);
}