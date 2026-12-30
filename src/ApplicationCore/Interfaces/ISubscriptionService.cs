using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public record SubscriptionPlan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);

public record SubscriptionDetails(long Id, SubscriptionPlan Plan, string? Currency, string State,
    DateTimeOffset? NextBillingDate);

public record Enrollment(SubscriptionDetails Subscription, bool Created);

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);
    Task<Enrollment> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken);
}
