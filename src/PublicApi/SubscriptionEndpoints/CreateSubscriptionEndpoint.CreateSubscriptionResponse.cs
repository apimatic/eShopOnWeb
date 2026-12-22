using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscriptionDto Subscription { get; set; } = new();

    /// <summary>
    /// False when the shopper was already subscribed to the plan and the existing
    /// subscription is returned instead of creating a duplicate (idempotent replay).
    /// </summary>
    public bool Created { get; set; }
}