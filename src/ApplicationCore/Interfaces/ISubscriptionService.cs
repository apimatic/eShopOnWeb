using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken);
    Task<Enrollment> SubscribeAsync(string userId, string email, string planHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(string userId, CancellationToken cancellationToken);
}

public record SubscriptionPlan(string Handle, string Name, long PriceInCents, string Currency,
    int Interval, string IntervalUnit);

public record SubscriptionDetails(long Id, SubscriptionPlan Plan, string State, DateTimeOffset? NextBillingDate);

public record Enrollment(SubscriptionDetails Subscription, bool Created);
