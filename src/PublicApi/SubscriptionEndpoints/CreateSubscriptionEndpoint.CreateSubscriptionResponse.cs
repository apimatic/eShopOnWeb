using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse()
    {
    }

    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    /// <summary>The subscription — newly created, or an existing live one returned for idempotency.</summary>
    public UserSubscriptionDto Subscription { get; set; }

    /// <summary>True when this request created the subscription; false when an existing live subscription was returned.</summary>
    public bool Created { get; set; }
}