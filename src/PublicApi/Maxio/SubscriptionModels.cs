using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class PlanDto
{
    public string Handle { get; set; } = "";
    public string Name { get; set; } = "";
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string PlanHandle { get; set; } = "";
    public string PlanName { get; set; } = "";
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public string State { get; set; } = "";
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
}

public record PlanCatalog(IReadOnlyList<PlanDto> Plans, bool Truncated);
