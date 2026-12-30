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

    public SubscriptionDto Subscription { get; set; } = new();
}
