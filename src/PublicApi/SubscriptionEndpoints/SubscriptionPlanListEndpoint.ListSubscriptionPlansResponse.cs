using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse(Guid correlationId) : base(correlationId)
    {
    }

    public ListSubscriptionPlansResponse()
    {
    }

    public List<SubscriptionPlanDto> SubscriptionPlans { get; set; } = new List<SubscriptionPlanDto>();

    /// <summary>
    /// True when the plan list may have been cut short (the provider-side page loop hit its
    /// cap with a full last page) — the caller must treat the list as partial.
    /// </summary>
    public bool Truncated { get; set; }
}