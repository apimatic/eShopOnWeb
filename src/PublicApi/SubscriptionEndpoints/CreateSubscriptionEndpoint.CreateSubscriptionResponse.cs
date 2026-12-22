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
    public SubscriptionCustomerDto? Customer { get; set; }

    /// <summary>True when a new subscription was created; false when an existing live subscription was returned (idempotent re-subscribe).</summary>
    public bool Created { get; set; }
}