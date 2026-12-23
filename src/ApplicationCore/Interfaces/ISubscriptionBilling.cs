using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionBilling
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken);
    Task<Enrollment> SubscribeAsync(string userId, string email, string planHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<ShopperSubscription>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken);
}

public record SubscriptionPlan(string Handle, string Name, long PriceInCents, string Currency,
    int Interval, string IntervalUnit);

public record ShopperSubscription(long Id, string PlanHandle, string PlanName, long PriceInCents,
    string Currency, int Interval, string IntervalUnit, string State, DateTimeOffset? NextBillingDate);

public record Enrollment(ShopperSubscription Subscription, bool Created);
