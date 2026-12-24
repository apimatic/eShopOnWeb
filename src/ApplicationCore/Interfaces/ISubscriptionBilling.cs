using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionBilling
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken);
    Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<Subscription>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken);
}

public record SubscriptionPlan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);

public record Subscription(long Id, SubscriptionPlan Plan, string State, string? Currency, DateTimeOffset? NextBillingAt);

public record Enrollment(Subscription Subscription, bool Created);
