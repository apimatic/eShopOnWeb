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

    /// <summary>Null when the outcome could not be confirmed yet.</summary>
    public SubscriptionDto? Subscription { get; set; }

    public bool AlreadySubscribed { get; set; }

    public string Message { get; set; } = string.Empty;
}
