using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public bool HasTrial { get; set; }
    public bool HasSetupFee { get; set; }
    public bool RequiresPaymentMethod { get; set; }
    public bool IsDefault { get; set; }
}

public class SubscriptionDto
{
    public string PlanHandle { get; set; } = string.Empty;
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public string State { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingAt { get; set; }
    public int? MaxioSubscriptionId { get; set; }
    /// <summary>True when Maxio could not be read and this is the last stored snapshot.</summary>
    public bool Stale { get; set; }
}

public record PlanCatalog(IReadOnlyList<SubscriptionPlanDto> Plans, bool Truncated);

public record SubscribeResult(SubscriptionDto Subscription, bool Created);
