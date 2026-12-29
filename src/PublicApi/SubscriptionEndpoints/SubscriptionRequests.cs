using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequestBody
{
    public string? PlanHandle { get; set; }
}

public class SwitchRequestBody
{
    public string? PlanHandle { get; set; }
}

public class ListPlansResponse : BaseResponse
{
    public ListPlansResponse(System.Guid correlationId) : base(correlationId) { }
    public List<PlanDto> Plans { get; set; } = new();
    /// <summary>True when the plan list was cut short by the page cap.</summary>
    public bool Truncated { get; set; }
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(System.Guid correlationId) : base(correlationId) { }
    public SubscriptionDto? Subscription { get; set; }
    /// <summary>True when the caller already had this result (a repeated request).</summary>
    public bool Existing { get; set; }
}

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(System.Guid correlationId) : base(correlationId) { }
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}

public class SubscriptionError
{
    public int StatusCode { get; set; }
    public string Message { get; set; } = "";
    public IReadOnlyList<string> Details { get; set; } = new List<string>();
}
