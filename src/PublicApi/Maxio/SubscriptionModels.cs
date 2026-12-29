using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class PlanDto
{
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? State { get; set; }
    /// <summary>True while the subscription is in a live (non end-of-life) state.</summary>
    public bool IsActive { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public record PlanList(IReadOnlyList<PlanDto> Plans, bool IsTruncated);

/// <summary>A failure carrying the HTTP status the caller of our API should see.</summary>
public class BillingException : Exception
{
    public int Status { get; }
    public BillingException(int status, string message, Exception? inner = null) : base(message, inner) => Status = status;
}
