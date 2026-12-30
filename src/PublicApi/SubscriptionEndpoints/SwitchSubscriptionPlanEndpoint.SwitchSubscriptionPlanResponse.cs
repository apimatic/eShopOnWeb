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

    public SubscriptionDto Subscription { get; set; } = new();

    /// <summary>True when this request moved the plan; false when the subscription was already on it.</summary>
    public bool Changed { get; set; }
}
