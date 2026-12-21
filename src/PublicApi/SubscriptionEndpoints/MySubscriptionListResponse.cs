using System;
using System.Collections.Generic;
using Swashbuckle.AspNetCore.Annotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class MySubscriptionListResponse : BaseResponse
{
    public MySubscriptionListResponse(Guid correlationId) : base(correlationId)
    {
    }

    public MySubscriptionListResponse()
    {
    }

    [SwaggerSchema("Subscriptions held by Maxio for the token's user.")]
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}
