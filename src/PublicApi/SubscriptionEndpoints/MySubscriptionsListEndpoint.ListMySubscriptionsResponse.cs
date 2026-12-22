using System.Collections.Generic;
using System.Text.Json.Serialization;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Request for the caller's subscription list. The subscriber is attached by the endpoint from the
/// verified JWT and is never accepted from the request body.
/// </summary>
public class MySubscriptionsListRequest : BaseRequest
{
    [JsonIgnore]
    public Subscriber? Subscriber { get; set; }
}

/// <summary>Every subscription the authenticated shopper holds in Maxio.</summary>
public class ListMySubscriptionsResponse : BaseResponse
{
    public ListMySubscriptionsResponse()
    {
    }

    public ListMySubscriptionsResponse(System.Guid correlationId) : base(correlationId)
    {
    }

    public List<SubscriptionDto> Subscriptions { get; } = new();
}