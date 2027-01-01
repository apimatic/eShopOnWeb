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

public record SubscriptionPlan(string ProductHandle, string PlanName, long PriceInCents,
    string Currency, int Interval, string IntervalUnit);

public record Subscription(long SubscriptionId, string ProductHandle, string PlanName,
    long PriceInCents, string Currency, int Interval, string IntervalUnit,
    string State, DateTimeOffset? NextBillingDate);

public record Enrollment(Subscription Subscription, bool Created);
