using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public record SubscriptionPlan(string ProductHandle, string Name, long PriceInCents, int Interval, string IntervalUnit);

public record Subscription(long Id, SubscriptionPlan Plan, string Currency, string State, DateTimeOffset? NextBillingAt);

public interface ISubscriptionBilling
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<Subscription>> ListAsync(string userId, CancellationToken cancellationToken);
    Task<(Subscription Subscription, bool Created)> SubscribeAsync(string userId, string email,
        string productHandle, CancellationToken cancellationToken);
}
