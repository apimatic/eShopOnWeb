using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse() { }
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId) { }

    public IReadOnlyList<SubscriptionPlanDto> Plans { get; set; } = [];

    /// <summary>True when the provider list was cut short at the application page cap.</summary>
    public bool Truncated { get; set; }
}

public class SubscribeRequest : BaseRequest
{
    public string PlanHandle { get; set; } = string.Empty;
}

public class SubscribeResponse : BaseResponse
{
    public SubscribeResponse() { }
    public SubscribeResponse(Guid correlationId) : base(correlationId) { }

    public SubscriptionDto? Subscription { get; set; }
}

public class MySubscriptionListResponse : BaseResponse
{
    public MySubscriptionListResponse() { }
    public MySubscriptionListResponse(Guid correlationId) : base(correlationId) { }

    public IReadOnlyList<SubscriptionDto> Subscriptions { get; set; } = [];
}
