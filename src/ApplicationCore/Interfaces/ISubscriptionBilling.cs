using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionBilling
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);
    Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken);
}

public sealed record SubscriptionPlan(string ProductHandle, string Name, long PriceInCents,
    int Interval, string IntervalUnit);

public sealed record Subscription(long Id, SubscriptionPlan Plan, string Currency, string State,
    DateTimeOffset? NextBillingDate);

public sealed record Enrollment(Subscription Subscription, bool Created);
