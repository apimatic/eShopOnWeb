using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class PlanDto
{
    public string Handle { get; set; } = "";
    public string? Name { get; set; }
    public string? Description { get; set; }
    public decimal? Price { get; set; }
    public long? PriceInCents { get; set; }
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
    public long? PriceInCents { get; set; }
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }
    public bool IsActive { get; set; }
}

public class PlansResponse : BaseResponse
{
    public PlansResponse(Guid correlationId) : base(correlationId) { }
    public PlansResponse() { }
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the plan list could not be read to the end.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionDetailResponse : BaseResponse
{
    public SubscriptionDetailResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionDetailResponse() { }
    public SubscriptionDto? Subscription { get; set; }
}

public class SubscriptionsResponse : BaseResponse
{
    public SubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionsResponse() { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

public class PlanHandleRequest
{
    public string? PlanHandle { get; set; }
}

public class ErrorBody
{
    public int StatusCode { get; set; }
    public string Message { get; set; } = "";
}
