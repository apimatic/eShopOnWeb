using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MySubscriptionListRequest : BaseRequest
{
    public MySubscriptionListRequest()
    {
    }

    public MySubscriptionListRequest(string userId)
    {
        UserId = userId;
    }

    /// <summary>Resolved from the bearer token; never taken from the query string.</summary>
    public string UserId { get; set; } = string.Empty;
}

public sealed class MySubscriptionListResponse : BaseResponse
{
    public MySubscriptionListResponse(Guid correlationId) : base(correlationId)
    {
    }

    public MySubscriptionListResponse()
    {
    }

    public List<SubscriptionView> Subscriptions { get; set; } = new();
}
