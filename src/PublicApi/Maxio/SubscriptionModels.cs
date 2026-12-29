using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = "";
    public string Name { get; set; } = "";
    public decimal Price { get; set; }
    public long PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string PlanHandle { get; set; } = "";
    public string PlanName { get; set; } = "";
    public decimal Price { get; set; }
    public string State { get; set; } = "";
    public bool IsActive { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class PlanListResult
{
    public IReadOnlyList<SubscriptionPlanDto> Plans { get; set; } = Array.Empty<SubscriptionPlanDto>();
    /// <summary>True when the page ceiling was hit and the listing may be incomplete.</summary>
    public bool Truncated { get; set; }
}

/// <summary>A failure already translated to a caller-safe status and message.</summary>
public class SubscriptionException : Exception
{
    public int Status { get; }
    public SubscriptionException(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;
}
