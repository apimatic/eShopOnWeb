using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>The authenticated shopper, taken from the JWT / identity store.</summary>
public record Subscriber(string Reference, string Email);

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class ListSubscriptionPlansResponse
{
    public List<SubscriptionPlanDto> Plans { get; set; } = new();

    /// <summary>True when the page cap stopped the listing before the end: the list is incomplete.</summary>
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
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class SubscriptionResult
{
    public SubscriptionDto Subscription { get; set; } = new();

    /// <summary>True when the request was a repeat answered by an existing subscription.</summary>
    public bool AlreadyApplied { get; set; }
}

public class ListSubscriptionsResponse
{
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

public class SubscribeRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchRequest
{
    public string? PlanHandle { get; set; }
}
