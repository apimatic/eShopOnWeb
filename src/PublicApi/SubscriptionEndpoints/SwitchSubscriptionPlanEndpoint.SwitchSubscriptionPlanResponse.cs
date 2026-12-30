using System;
using Microsoft.eShopWeb.PublicApi.Billing;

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

    /// <summary>False when the subscription was already on the requested plan.</summary>
    public bool Changed { get; set; }
}
