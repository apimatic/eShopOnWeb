using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public enum SubscribeOutcome
{
    Created,
    Existing,
    PlanNotFound,
    RequiresPaymentMethod
}

public sealed record SubscribeResult(SubscribeOutcome Outcome, SubscriptionDto? Subscription)
{
    public bool Created => Outcome == SubscribeOutcome.Created;
}

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken);

    Task<SubscribeResult> SubscribeAsync(ShopperIdentity shopper, string planHandle, CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(ShopperIdentity shopper, CancellationToken cancellationToken);
}
