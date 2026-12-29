using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class SubscriptionDto
{
    public int SubscriptionId { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string? State { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
}

public class SubscriptionListResult
{
    public IReadOnlyList<SubscriptionDto> Items { get; set; } = Array.Empty<SubscriptionDto>();
    public bool Truncated { get; set; }
}

public class PlanListResult
{
    public IReadOnlyList<SubscriptionPlanDto> Items { get; set; } = Array.Empty<SubscriptionPlanDto>();
    public bool Truncated { get; set; }
}

/// <summary>Outcome of a subscribe/switch/cancel. <see cref="AlreadyApplied"/> is true when the request was a repeat.</summary>
public class SubscriptionActionResult
{
    public SubscriptionDto Subscription { get; set; } = new();
    public bool AlreadyApplied { get; set; }
}

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class SwitchSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionPlansResponse() { }
    public List<SubscriptionPlanDto> Plans { get; set; } = new();
    public bool Truncated { get; set; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public ListMySubscriptionsResponse() { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
    public bool Truncated { get; set; }
}

public class SubscriptionActionResponse : BaseResponse
{
    public SubscriptionActionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionActionResponse() { }
    public SubscriptionDto Subscription { get; set; } = new();
    public bool AlreadyApplied { get; set; }
}
