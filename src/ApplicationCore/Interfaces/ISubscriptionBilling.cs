using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public record SubscriptionCatalog(string Currency, IReadOnlyList<SubscriptionPlan> Plans);

public record SubscriptionPlan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);

public record ShopperSubscription(long Id, SubscriptionPlan Plan, string Currency, string State, DateTimeOffset? NextBillingDate);

public record SignupResult(ShopperSubscription Subscription, bool Created);

public interface ISubscriptionBilling
{
    Task<SubscriptionCatalog> ListPlansAsync(CancellationToken cancellationToken);
    Task<SignupResult> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken);
}
