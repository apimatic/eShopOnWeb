using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public record SubscriptionPlan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);

public record ShopperSubscription(long Id, SubscriptionPlan Plan, string? Currency, string State,
    DateTimeOffset? NextBillingDate);

public record Enrollment(ShopperSubscription Subscription, bool Created);

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken);
    Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<ShopperSubscription>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken);
}
