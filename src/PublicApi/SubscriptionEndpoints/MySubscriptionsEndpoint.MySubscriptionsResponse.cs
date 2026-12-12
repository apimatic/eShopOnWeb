using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class MySubscriptionsRequest : BaseRequest
{
    /// <summary>Set from the caller's access token.</summary>
    [JsonIgnore]
    public string UserName { get; set; } = string.Empty;
}

public class MySubscriptionsResponse : BaseResponse
{
    public MySubscriptionsResponse(Guid correlationId) : base(correlationId)
    {
    }

    public MySubscriptionsResponse()
    {
    }

    public List<SubscriptionDto> Subscriptions { get; set; } = new();

    /// <summary>True while a subscribe request is still being confirmed with the billing provider.</summary>
    public bool PendingConfirmation { get; set; }
}
