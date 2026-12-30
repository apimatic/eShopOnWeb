using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = "";
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public string? State { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
}

/// <summary>A list plus whether it is the complete answer (false when the page ceiling was hit).</summary>
public class ListResult<T>
{
    public List<T> Items { get; set; } = new();
    public bool IsComplete { get; set; } = true;
}

/// <summary>A failure already translated to a caller-safe status and message.</summary>
public class SubscriptionException : Exception
{
    public int StatusCode { get; }
    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner)
        => StatusCode = statusCode;
}
