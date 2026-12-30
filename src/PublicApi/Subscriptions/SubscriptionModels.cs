using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class PlanDto
{
    public string Handle { get; set; } = "";
    public string Name { get; set; } = "";
    public decimal Price { get; set; }
    public long PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class PlanList
{
    public IReadOnlyList<PlanDto> Plans { get; set; } = Array.Empty<PlanDto>();
    /// <summary>True when the page cap stopped the walk, so more plans may exist.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string PlanHandle { get; set; } = "";
    public string PlanName { get; set; } = "";
    public decimal Price { get; set; }
    public long PriceInCents { get; set; }
    public string State { get; set; } = "";
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public enum SubscriptionFailureKind
{
    /// <summary>The caller asked for something invalid (unknown plan handle...).</summary>
    BadRequest,
    /// <summary>Unknown subscription, or one that belongs to someone else.</summary>
    NotFound,
    /// <summary>Maxio refused the request (422).</summary>
    Rejected,
    /// <summary>The write may or may not have taken effect.</summary>
    UnknownOutcome,
    /// <summary>Maxio (or our credentials/quota) is unavailable.</summary>
    Unavailable,
}

/// <summary>Caller-safe failure; Message never contains SDK internals.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionFailureKind Kind { get; }
    public SubscriptionException(SubscriptionFailureKind kind, string message, Exception? inner = null)
        : base(message, inner) { Kind = kind; }
}
