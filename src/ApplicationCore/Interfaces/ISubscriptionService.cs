using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

public record SubscriptionPlan(string Handle, string Name, string? Description, decimal Price,
    int? IntervalCount, string? IntervalUnit);

public record SubscriptionPlanList(IReadOnlyList<SubscriptionPlan> Plans, bool Truncated);

public record SubscriptionInfo(int SubscriptionId, string PlanHandle, string PlanName, decimal Price, string State,
    DateTimeOffset? NextBillingDate);

public interface ISubscriptionService
{
    string? DefaultPlanHandle { get; }

    Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken);

    Task<SubscriptionInfo> SubscribeAsync(string userKey, string planHandle, CancellationToken cancellationToken);

    Task<IReadOnlyList<SubscriptionInfo>> GetSubscriptionsAsync(string userKey, CancellationToken cancellationToken);
}
