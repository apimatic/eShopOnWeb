using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchSubscriptionPlanResponse : BaseResponse
{
    public SwitchSubscriptionPlanResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SwitchSubscriptionPlanResponse()
    {
    }

    public SubscriptionDto? Subscription { get; set; }

    /// <summary>True when the subscription was already on the requested plan and nothing changed.</summary>
    public bool AlreadyOnPlan { get; set; }
}
