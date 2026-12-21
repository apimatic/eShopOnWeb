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

    public UserSubscriptionDto Subscription { get; set; } = new();

    /// <summary>False when an existing subscription was returned for a repeated request.</summary>
    public bool Created { get; set; }
}
