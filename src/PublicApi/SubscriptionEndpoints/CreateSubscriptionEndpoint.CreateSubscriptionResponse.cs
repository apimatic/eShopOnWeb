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

    public SubscriptionDto Subscription { get; set; } = new();

    /// <summary>
    /// False when the user was already subscribed to this plan and the existing
    /// subscription is returned instead of creating a duplicate.
    /// </summary>
    public bool WasNewlyCreated { get; set; }
}