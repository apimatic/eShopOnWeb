using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class PlanDto
{
    public string Handle { get; set; } = "";
    public string? Name { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class PlanList
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the page ceiling stopped the walk and the list may be incomplete.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class SubscribeBody
{
    public string? PlanHandle { get; set; }
}

public class SwitchBody
{
    public string? PlanHandle { get; set; }
}

/// <summary>A failure already translated to a caller-safe status and message.</summary>
public class SubscriptionException : Exception
{
    public int Status { get; }
    public SubscriptionException(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;
}
