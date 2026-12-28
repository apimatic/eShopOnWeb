using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
}

public class SubscriptionDto
{
    public int Id { get; set; }
    public string State { get; set; } = "";
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price => PriceInCents / 100m;
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }
    public List<SubscriptionPlanDto> Plans { get; set; } = new();
    /// <summary>True when the page cap stopped the walk: the list may be incomplete.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionResultResponse : BaseResponse
{
    public SubscriptionResultResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionDto? Subscription { get; set; }
}

public class ListSubscriptionsResponse : BaseResponse
{
    public ListSubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
    public int Count => Subscriptions.Count;
}

public class SubscribeBody
{
    public string? PlanHandle { get; set; }
}

public class SwitchPlanBody
{
    public string? PlanHandle { get; set; }
}

public class SubscriptionRequest : BaseRequest
{
    public string UserName { get; init; } = "";
    public int SubscriptionId { get; init; }
    public string? PlanHandle { get; init; }
}
