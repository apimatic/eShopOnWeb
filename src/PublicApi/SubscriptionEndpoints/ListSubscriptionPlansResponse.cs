using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListSubscriptionPlansResponse : BaseResponse
{
    public ListSubscriptionPlansResponse() { }

    public ListSubscriptionPlansResponse(System.Guid correlationId) : base(correlationId) { }

    public List<SubscriptionPlanDto> Plans { get; } = new();
}
