using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class PlanDto
{
    public string Handle { get; set; } = "";
    public string Name { get; set; } = "";
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class PlanListDto
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the page cap was reached; the list may be incomplete.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public string? State { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
}

public enum SubscriptionFailure { BadRequest, PlanNotOffered, NotFound, Refused, Unavailable, Timeout }

public class SubscriptionException : Exception
{
    public SubscriptionFailure Failure { get; }
    public SubscriptionException(SubscriptionFailure failure, string message, Exception? inner = null) : base(message, inner)
        => Failure = failure;
}
