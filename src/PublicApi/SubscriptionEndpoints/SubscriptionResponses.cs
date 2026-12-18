using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Handle of the subscription plan (Maxio product handle) to subscribe to.
    /// </summary>
    public string? PlanHandle { get; init; }

    /// <summary>
    /// Optional alias for PlanHandle.
    /// </summary>
    public string? ProductHandle { get; init; }

    /// <summary>
    /// Optional alias for PlanHandle.
    /// </summary>
    public string? Plan { get; init; }

    public string ResolvePlanHandle()
    {
        return PlanHandle ?? ProductHandle ?? Plan ?? string.Empty;
    }
}

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public CreateSubscriptionResponse()
    {
    }

    public SubscriptionDto Subscription { get; set; } = new();
    public bool AlreadyExisted { get; set; }
}

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public MySubscriptionsResponse()
    {
    }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}
