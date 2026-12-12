using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken);

    /// <param name="userName">The authenticated eShop user name (from the token, never from the request body).</param>
    /// <param name="email">The user's e-mail address, used for the billing customer.</param>
    /// <param name="planHandle">The plan to enroll in; must be one <see cref="GetPlansAsync"/> returns.</param>
    Task<SubscribeResult> SubscribeAsync(string userName, string email, string planHandle, CancellationToken cancellationToken);

    Task<MySubscriptionsResult> GetMySubscriptionsAsync(string userName, CancellationToken cancellationToken);
}
