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

    /// <summary>Created, AlreadySubscribed or AwaitingConfirmation</summary>
    public string Outcome { get; set; } = string.Empty;

    /// <summary>Null only while the outcome is AwaitingConfirmation</summary>
    public SubscriptionDto? Subscription { get; set; }
}
