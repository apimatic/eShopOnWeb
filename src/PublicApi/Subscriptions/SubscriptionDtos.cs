using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class PlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class ListPlansResponse
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the plan walk stopped at its page cap: the list may be incomplete.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public string? State { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public string? Reference { get; set; }
}

public class ListSubscriptionsResponse
{
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
    /// <summary>True when the listing stopped at its page cap: the list may be incomplete.</summary>
    public bool Truncated { get; set; }
}

public class SubscribeRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanRequest
{
    public string? PlanHandle { get; set; }
}

/// <summary>An error that maps to an HTTP status the caller can act on.</summary>
public class SubscriptionException : Exception
{
    public int Status { get; }
    public SubscriptionException(int status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }
}
