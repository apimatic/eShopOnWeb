using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record Caller(string UserKey, string Email, string FirstName, string LastName);

public class PlanDto
{
    public string Handle { get; set; } = "";
    public string? Name { get; set; }
    public decimal? Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class PlanCatalog
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the page ceiling was hit before the end of the list: Plans is incomplete.</summary>
    public bool IsTruncated { get; set; }
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public decimal? Price { get; set; }
    public string? State { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}
