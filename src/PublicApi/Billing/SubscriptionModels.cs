using System.Threading;
using System.Threading.Tasks;
using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanView(string Handle, string? Name, long? PriceInCents, decimal? Price, int? Interval, string? IntervalUnit);

public record PlanCatalog(IReadOnlyList<PlanView> Plans, bool IsComplete, int? NextPage);

public record SubscriptionView(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    decimal? Price,
    string State,
    DateTimeOffset? NextBillingAt,
    DateTimeOffset? CurrentPeriodEndsAt);

public interface ISubscriptionService
{
    Task<PlanCatalog> GetPlansAsync(CancellationToken ct);
    Task<SubscriptionView> SubscribeAsync(string userName, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionView>> GetMySubscriptionsAsync(string userName, CancellationToken ct);
    Task<SubscriptionView> SwitchAsync(string userName, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionView> CancelAsync(string userName, int subscriptionId, CancellationToken ct);
}
