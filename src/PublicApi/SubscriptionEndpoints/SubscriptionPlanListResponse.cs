using System;
using System.Collections.Generic;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanListResponse : BaseResponse
{
    public SubscriptionPlanListResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscriptionPlanListResponse()
    {
    }

    [SwaggerSchema("Plans currently offered by the configured Maxio product family.")]
    public List<SubscriptionPlanDto> Plans { get; set; } = new();

    [SwaggerSchema("True when the catalog was cut short at the page cap.")]
    public bool Truncated { get; set; }
}
