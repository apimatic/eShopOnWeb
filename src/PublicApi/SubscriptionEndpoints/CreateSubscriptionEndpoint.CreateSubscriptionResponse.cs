using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public CreateSubscriptionResponse()
    {
    }

    /// <summary><c>created</c>, <c>already_subscribed</c> or <c>pending</c>.</summary>
    public string Result { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;

    /// <summary>Null only while the result is <c>pending</c>.</summary>
    public SubscriptionDto? Subscription { get; set; }
}
