using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class PlanDto
{
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public decimal? Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string? State { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public decimal? Price { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
}

/// <summary>A (possibly cut-short) list. Truncated/NextPage tell the caller more exists.</summary>
public class PagedResult<T>
{
    public List<T> Items { get; set; } = new();
    public bool Truncated { get; set; }
    public int? NextPage { get; set; }
}

public enum SubscriptionFailure { NotFound, InvalidPlan, Refused, Unavailable }

/// <summary>Caller-safe failure; carries no SDK types or messages.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionFailure Failure { get; }
    public SubscriptionException(SubscriptionFailure failure, string message, Exception? inner = null)
        : base(message, inner) { Failure = failure; }
}
