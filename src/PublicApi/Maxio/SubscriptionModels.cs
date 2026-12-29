using System.Threading;
using System.Threading.Tasks;
using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public string State { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public record PlanCatalog(IReadOnlyList<SubscriptionPlanDto> Plans, bool Truncated);

public record SubscribeResult(SubscriptionDto Subscription, bool Created);

public interface ISubscriptionService
{
    Task<PlanCatalog> ListPlansAsync(CancellationToken ct);
    Task<SubscribeResult> SubscribeAsync(string username, string? planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string username, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(string username, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(string username, int subscriptionId, CancellationToken ct);
}
