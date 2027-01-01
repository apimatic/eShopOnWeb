using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public record SubscriptionPlan(string ProductHandle, string Name, long PriceInCents, string Currency,
    int Interval, string IntervalUnit);

public record ShopperSubscription(long Id, SubscriptionPlan Plan, string State, DateTimeOffset? NextBillingAt);

public record Enrollment(ShopperSubscription Subscription, bool Created);

public interface ISubscriptionBilling
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<ShopperSubscription>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken);
    Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken);
}
