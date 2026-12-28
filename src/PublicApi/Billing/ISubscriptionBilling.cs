using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Recurring-subscription billing, with Maxio Advanced Billing as the system of record.
/// <paramref name="userKey"/> is the eShop user's identity taken from the JWT, never from a request body.
/// All failures surface as <see cref="BillingException"/>.
/// </summary>
public interface ISubscriptionBilling
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken ct);
    Task<UserSubscription> SubscribeAsync(string userKey, string planHandle, CancellationToken ct);
    Task<System.Collections.Generic.IReadOnlyList<UserSubscription>> ListSubscriptionsAsync(string userKey, CancellationToken ct);
    Task<UserSubscription> SwitchPlanAsync(string userKey, int subscriptionId, string planHandle, CancellationToken ct);
    Task<UserSubscription> CancelAsync(string userKey, int subscriptionId, CancellationToken ct);
}
