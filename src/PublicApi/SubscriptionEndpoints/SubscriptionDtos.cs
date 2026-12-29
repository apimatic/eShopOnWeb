using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class PlanBody
{
    /// <summary>Handle of the plan, as returned by GET /api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }
}

public class SubscriptionRequest : BaseRequest
{
    public string User { get; init; } = string.Empty;
    public int? SubscriptionId { get; init; }
    public string? PlanHandle { get; init; }
    public System.Threading.CancellationToken RequestAborted { get; init; }
}

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse(Guid correlationId) : base(correlationId) { }
    public ListPlansResponse() { }
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the plan list was cut short by the page cap.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionResponse() { }
    public SubscriptionDto? Subscription { get; set; }
}

public class ListSubscriptionsResponse : BaseResponse
{
    public ListSubscriptionsResponse(Guid correlationId) : base(correlationId) { }
    public ListSubscriptionsResponse() { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
    public bool Truncated { get; set; }
}
