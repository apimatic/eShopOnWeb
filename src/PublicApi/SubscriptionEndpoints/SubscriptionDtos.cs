using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class PlanDto
{
    public string Handle { get; set; } = "";
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price => PriceInCents.HasValue ? PriceInCents.Value / 100m : null;
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public bool? RequireCreditCard { get; set; }
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the page cap was hit: the list may be incomplete.</summary>
    public bool Truncated { get; set; }
}

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan; when absent the configured default plan is used.</summary>
    public string? PlanHandle { get; set; }
}

public class SubscriptionDto
{
    public int? Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price => PriceInCents.HasValue ? PriceInCents.Value / 100m : null;
    public string? State { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public string? Reference { get; set; }
}

public class SubscribeResponse : BaseResponse
{
    public SubscribeResponse() { }
    public SubscribeResponse(System.Guid correlationId) : base(correlationId) { }
    public SubscriptionDto? Subscription { get; set; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
    public bool Truncated { get; set; }
}
