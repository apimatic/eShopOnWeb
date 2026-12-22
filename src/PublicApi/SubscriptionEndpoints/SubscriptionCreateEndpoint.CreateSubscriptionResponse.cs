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
    /// True when this request created a new subscription (HTTP 201); false when an existing
    /// subscription to the same plan was returned idempotently (HTTP 200).
    /// </summary>
    public bool Created { get; set; }
}