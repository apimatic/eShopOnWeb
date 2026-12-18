using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class GetSubscriptionPlansRequest : BaseRequest
{
}

public class GetSubscriptionPlansResponse : BaseResponse
{
    public GetSubscriptionPlansResponse()
    {
    }

    public GetSubscriptionPlansResponse(System.Guid correlationId) : base(correlationId)
    {
    }

    public string? ProductFamilyHandle { get; set; }
    public List<SubscriptionPlanDto> Plans { get; set; } = new();
}
