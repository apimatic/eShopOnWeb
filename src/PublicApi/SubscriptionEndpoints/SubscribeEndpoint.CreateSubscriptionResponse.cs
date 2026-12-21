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

    public SubscriptionDto? Subscription { get; set; }

    /// <summary>
    /// The Maxio customer id that owns the subscription.
    /// </summary>
    public long MaxioCustomerId { get; set; }

    /// <summary>
    /// False when an existing active subscription was returned instead of creating a new
    /// one (idempotent replay of a duplicate request).
    /// </summary>
    public bool Created { get; set; }
}