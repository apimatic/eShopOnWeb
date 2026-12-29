using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of one of the plans returned by GET /api/subscription-plans.</summary>
    public string PlanHandle { get; set; } = "";
}

public class SwitchSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to move to.</summary>
    public string PlanHandle { get; set; } = "";
}

public class ListSubscriptionPlansResponse : BaseResponse
{
    public List<PlanDto> Plans { get; set; } = new();

    /// <summary>False when the plan list was cut short and may be missing plans.</summary>
    public bool IsComplete { get; set; } = true;
}

public class SubscriptionResponse : BaseResponse
{
    public SubscriptionResponse(System.Guid correlationId) : base(correlationId)
    {
    }

    public SubscriptionResponse()
    {
    }

    public SubscriptionDto Subscription { get; set; } = new();

    /// <summary>True when the shopper already held this subscription and nothing new was created.</summary>
    public bool AlreadySubscribed { get; set; }
}

public class ListMySubscriptionsResponse : BaseResponse
{
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}
