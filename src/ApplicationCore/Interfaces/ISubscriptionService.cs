using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public record Shopper(string Id, string Email);
public record SubscriptionPlan(string ProductHandle, string Name, long PriceInCents, int Interval, string IntervalUnit);
public record SubscriptionPlans(IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);
public record SubscriptionInfo(int Id, SubscriptionPlan Plan, string? Currency, string State,
    DateTimeOffset? NextBillingDate, DateTimeOffset? CurrentPeriodEndsAt);
public record MySubscriptions(IReadOnlyList<SubscriptionInfo> Subscriptions, bool IsPending);
public record Enrollment(SubscriptionInfo? Subscription, bool Created, bool IsPending);

public interface ISubscriptionService
{
    Task<SubscriptionPlans> ListPlansAsync(CancellationToken cancellationToken);
    Task<Enrollment> SubscribeAsync(Shopper shopper, string productHandle, CancellationToken cancellationToken);
    Task<MySubscriptions> ListMineAsync(Shopper shopper, CancellationToken cancellationToken);
}
