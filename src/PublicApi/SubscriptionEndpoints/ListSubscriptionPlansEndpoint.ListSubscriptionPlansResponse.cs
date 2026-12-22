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

    public string? ProductFamilyHandle { get; set; }
    public string? ProductFamilyName { get; set; }
    public List<SubscriptionPlanDto> Plans { get; set; } = new();
    public List<SubscriptionComponentDto> Components { get; set; } = new();
}