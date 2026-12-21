using System;
using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlansListResponse : BaseResponse
{
    public SubscriptionPlansListResponse(Guid correlationId) : base(correlationId) { }
    public SubscriptionPlansListResponse() { }

    public List<SubscriptionPlanDto> Plans { get; set; } = new();
    public bool MayBeTruncated { get; set; }
}
