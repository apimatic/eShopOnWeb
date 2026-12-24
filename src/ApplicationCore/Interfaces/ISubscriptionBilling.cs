using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public record SubscriptionPlan(string ProductHandle, string Name, long PriceInCents, string Currency,
    int Interval, string IntervalUnit);

public record Subscription(long Id, SubscriptionPlan Plan, string State, DateTimeOffset? NextBillingDate);

public record Enrollment(Subscription Subscription, bool Created);

public interface ISubscriptionBilling
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);
    Task<Enrollment?> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken);
}
