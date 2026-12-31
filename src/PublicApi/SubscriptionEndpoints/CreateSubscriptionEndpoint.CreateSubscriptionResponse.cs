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

    /// <summary>False when the shopper already held this subscription.</summary>
    public bool Created { get; set; }

    public SubscriptionDto Subscription { get; set; } = new();
}
