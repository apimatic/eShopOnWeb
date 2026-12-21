using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public bool RequiresPaymentMethod { get; set; }
}

public sealed class SubscriptionDto
{
    public int Id { get; set; }
    public string Reference { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public decimal Price { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public int CustomerId { get; set; }
}

public sealed class SubscriptionPlanList
{
    public List<SubscriptionPlanDto> Plans { get; } = new();

    /// <summary>
    /// The provider list call is capped at 200 items and does not report a total. When
    /// the cap is hit the caller is told explicitly rather than receiving a partial list.
    /// </summary>
    public bool MayBeTruncated { get; set; }
}
