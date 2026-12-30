using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public interface ISubscriptionBilling
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(string userId, CancellationToken cancellationToken);
    Task<Enrollment> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken);
}

public record Subscriber(string UserId, string Email, string FirstName, string LastName);

public record SubscriptionPlan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);

public record Subscription(long Id, SubscriptionPlan Plan, string? Currency, string State, DateTimeOffset? NextBillingDate);

public record Enrollment(Subscription Subscription, bool Created);
