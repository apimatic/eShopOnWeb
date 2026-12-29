using System.Threading;
using System.Threading.Tasks;
using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class PlanDto
{
    public string Handle { get; set; } = "";
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class PlanCatalogResult
{
    public IReadOnlyList<PlanDto> Plans { get; set; } = Array.Empty<PlanDto>();
    /// <summary>False when the page cap was hit and more plans may exist.</summary>
    public bool IsComplete { get; set; } = true;
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public string State { get; set; } = "";
    public bool IsActive { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class BillingUser
{
    public string Id { get; set; } = "";
    public string? UserName { get; set; }
    public string? Email { get; set; }
}

public interface ISubscriptionService
{
    Task<PlanCatalogResult> GetPlansAsync(CancellationToken ct);
    Task<SubscriptionDto> SubscribeAsync(BillingUser user, string planHandle, CancellationToken ct);
    Task<IReadOnlyList<SubscriptionDto>> ListAsync(BillingUser user, CancellationToken ct);
    Task<SubscriptionDto> SwitchAsync(BillingUser user, int subscriptionId, string planHandle, CancellationToken ct);
    Task<SubscriptionDto> CancelAsync(BillingUser user, int subscriptionId, CancellationToken ct);
}
