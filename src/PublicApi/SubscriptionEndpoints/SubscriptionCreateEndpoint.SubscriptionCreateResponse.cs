using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionCreateResponse : BaseResponse
{
    public SubscriptionCreateResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscriptionCreateResponse()
    {
    }

    /// <summary>The resulting subscription: plan, price, state and next billing date.</summary>
    public SubscriptionDto? Subscription { get; set; }

    /// <summary>
    /// True when a new subscription was created (HTTP 201); false when the shopper's existing
    /// subscription for the plan was returned unchanged (HTTP 200, idempotent re-submit).
    /// </summary>
    public bool Created { get; set; }
}