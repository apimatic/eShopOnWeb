using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public record SubscriptionPlan(string ProductHandle, string Name, long PriceInCents, int Interval, string IntervalUnit);

public record SubscriptionDetails(int Id, string? ProductHandle, string? PlanName, long? PriceInCents,
    string? Currency, string State, DateTimeOffset? NextBillingDate, DateTimeOffset? CurrentPeriodEndsAt);

public interface ISubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlan>> GetAvailablePlansAsync(CancellationToken ct);
    Task<SubscriptionDetails> SubscribeAsync(string userId, string email, string productHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(string userId, CancellationToken ct);
}
