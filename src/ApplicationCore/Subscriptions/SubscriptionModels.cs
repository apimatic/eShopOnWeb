using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>The signed-in eShopOnWeb user, as resolved from the JWT.</summary>
public record SubscriberIdentity(string UserId, string Email);

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public string State { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class SubscriptionListResult
{
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
    /// <summary>True when the provider may have returned only part of the customer's subscriptions.</summary>
    public bool Truncated { get; set; }
}

public enum SubscriptionFailure
{
    Invalid,        // 422 - caller sent something that cannot be accepted
    NotFound,       // 404
    Unavailable,    // 503 - provider throttling / down / unreachable
    Timeout,        // 504
    Gateway,        // 502 - our credentials/config or unreadable provider answer
    CatalogIncomplete
}

public class SubscriptionException : Exception
{
    public SubscriptionFailure Failure { get; }
    public SubscriptionException(SubscriptionFailure failure, string message, Exception? inner = null)
        : base(message, inner) => Failure = failure;
}
