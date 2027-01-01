using System.Threading.Tasks;
using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record PlanDto(string Handle, string Name, string? Description, long PriceInCents, decimal Price, int? Interval, string? IntervalUnit);

public record PlanCatalog(IReadOnlyList<PlanDto> Plans, bool IsComplete);

public record SubscriptionDto(
    int SubscriptionId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    decimal? Price,
    int? Interval,
    string? IntervalUnit,
    string State,
    bool IsActive,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CanceledAt);

public record MySubscriptions(IReadOnlyList<SubscriptionDto> Subscriptions, bool MayBeTruncated);

public interface ISubscriptionService
{
    Task<PlanCatalog> ListPlansAsync(System.Threading.CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(string userName, string? planHandle, System.Threading.CancellationToken ct);
    Task<MySubscriptions> ListMineAsync(string userName, System.Threading.CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(string userName, int subscriptionId, string planHandle, System.Threading.CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string userName, int subscriptionId, System.Threading.CancellationToken ct);
}
