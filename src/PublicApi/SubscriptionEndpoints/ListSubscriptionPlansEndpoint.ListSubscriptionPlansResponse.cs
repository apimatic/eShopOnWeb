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

    /// <summary>The subscribable plans of the configured Maxio product family.</summary>
    public List<SubscriptionPlanDto> Plans { get; set; } = new();

    /// <summary>The billable add-on components of the configured Maxio product family.</summary>
    public List<SubscriptionComponentDto> Components { get; set; } = new();
}