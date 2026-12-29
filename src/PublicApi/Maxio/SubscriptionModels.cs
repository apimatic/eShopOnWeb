using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>The authenticated eShopOnWeb user as the billing service sees them.</summary>
public sealed record Subscriber(string Reference, string? UserName, string? Email);

public sealed class PlanDto
{
    public string Handle { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public sealed class PlanList
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>False when the walk stopped at the page cap and more plans may exist.</summary>
    public bool IsComplete { get; set; } = true;
}

public sealed class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public string? State { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public sealed class SubscriptionResult
{
    public SubscriptionDto Subscription { get; set; } = new();
    /// <summary>False when the request was a repeat and the existing record was returned.</summary>
    public bool Created { get; set; }
}

public sealed class SubscriptionList
{
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

/// <summary>A failure with a caller-safe message and the HTTP status the API should answer with.</summary>
public sealed class SubscriptionException : Exception
{
    public int StatusCode { get; }
    public SubscriptionException(int statusCode, string message, Exception? inner = null) : base(message, inner)
        => StatusCode = statusCode;
    public SubscriptionException(HttpStatusCode status, string message, Exception? inner = null) : this((int)status, message, inner) { }
}
