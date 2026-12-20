using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;

public sealed class SubscriptionPlanListResponse : BaseResponse
{
    public SubscriptionPlanListResponse() { }

    public SubscriptionPlanListResponse(Guid correlationId) : base(correlationId) { }

    public List<SubscriptionPlanDto> Plans { get; set; } = new();
}
