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
    /// True when the listing hit the service's page cap before a short page — the SDK's return type
    /// carries no page metadata, so this flag is how the caller learns the answer was cut short.
    /// </summary>
    public bool Truncated { get; set; }
}