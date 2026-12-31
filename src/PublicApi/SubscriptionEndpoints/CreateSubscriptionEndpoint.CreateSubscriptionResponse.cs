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

    /// <summary>created, already_subscribed or processing.</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>Null only while the status is processing.</summary>
    public SubscriptionDto? Subscription { get; set; }
    public string Message { get; set; } = string.Empty;
}
