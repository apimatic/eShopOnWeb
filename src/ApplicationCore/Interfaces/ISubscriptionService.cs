using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public record SubscriptionPlan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);
public record ShopperSubscription(int Id, SubscriptionPlan Plan, string? Currency, string State,
    DateTimeOffset? NextBillingDate, DateTimeOffset? NextAssessmentAt);

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct);
    Task<IReadOnlyList<ShopperSubscription>> ListMineAsync(string userId, CancellationToken ct);
    Task<ShopperSubscription> SubscribeAsync(string userId, string email, string productHandle, CancellationToken ct);
}
