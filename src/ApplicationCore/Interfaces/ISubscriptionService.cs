using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public record SubscriptionPlan(string Handle, string Name, long PriceInCents, string Currency,
    int Interval, string IntervalUnit);

public record Subscription(long Id, SubscriptionPlan Plan, string State, DateTimeOffset? NextBillingAt);

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<Subscription>> ListAsync(string userId, CancellationToken cancellationToken);
    Task<Subscription> SubscribeAsync(string userId, string email, string productHandle, CancellationToken cancellationToken);
}
