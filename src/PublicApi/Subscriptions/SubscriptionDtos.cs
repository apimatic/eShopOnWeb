using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class PlanDto
{
    public string Handle { get; set; } = "";
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class SubscriptionDto
{
    public int? Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public string? State { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
}

public class SubscriptionException : Exception
{
    public int StatusCode { get; }
    public int? RetryAfterSeconds { get; }
    public IReadOnlyList<string>? Details { get; }

    public SubscriptionException(int statusCode, string message, Exception? inner = null,
        IReadOnlyList<string>? details = null, int? retryAfterSeconds = null) : base(message, inner)
    {
        StatusCode = statusCode;
        Details = details;
        RetryAfterSeconds = retryAfterSeconds;
    }
}
