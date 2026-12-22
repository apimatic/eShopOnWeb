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

    public List<SubscriptionPlanDto> SubscriptionPlans { get; set; } = new();

    /// <summary>
    /// True when the plan list was cut short by the walk's safety page cap — the result is
    /// partial, not complete (the Maxio plans response carries no total-count field).
    /// </summary>
    public bool IsTruncated { get; set; }
}