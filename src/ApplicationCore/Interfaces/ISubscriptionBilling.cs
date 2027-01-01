using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionBilling
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);
    Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken);
}

public record SubscriptionPlan(string ProductHandle, string Name, long PriceInCents, string Currency,
    int Interval, string IntervalUnit);

public record ShopperSubscription(long Id, SubscriptionPlan Plan, string State, DateTimeOffset? NextBillingDate);

public record Enrollment(ShopperSubscription Subscription, bool Created);
