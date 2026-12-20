using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public interface ISubscriptionService
{
    /// <summary>Lists plans available in the configured Maxio product family.</summary>
    Task<SubscriptionCatalog> GetCatalogAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Ensures a Maxio customer exists for the eShopOnWeb user and subscribes them to the plan.
    /// Safe to call more than once for the same user and plan.
    /// </summary>
    Task<SubscriptionResult> SubscribeAsync(
        ApplicationUser user,
        SubscriptionPlanDto plan,
        CancellationToken cancellationToken);

    /// <summary>Lists subscriptions created for this user by eShopOnWeb.</summary>
    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(
        ApplicationUser user,
        CancellationToken cancellationToken);
}
