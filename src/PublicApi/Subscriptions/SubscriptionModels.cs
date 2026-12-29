using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class PlanView
{
    public string Handle { get; set; } = "";
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class PlanListResult
{
    public IReadOnlyList<PlanView> Plans { get; set; } = Array.Empty<PlanView>();

    /// <summary>True when the page ceiling stopped the walk before the family's list ended.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionView
{
    public int SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price => PriceInCents / 100m;
    public string? State { get; set; }
    public bool IsActive { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class SubscriptionOutcome
{
    public SubscriptionView Subscription { get; set; } = new();

    /// <summary>True when this call performed a Maxio write; false when an existing result was returned.</summary>
    public bool Created { get; set; }
}
