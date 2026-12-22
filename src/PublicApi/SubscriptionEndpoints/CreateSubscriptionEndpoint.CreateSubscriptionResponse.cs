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

    /// <summary>
    /// The caller's subscription — plan, price, state and next billing date as recorded
    /// by Maxio (the billing system of record).
    /// </summary>
    public SubscriptionDto Subscription { get; set; } = new SubscriptionDto();

    /// <summary>
    /// <c>true</c> when the caller already had a live subscription to this plan and no
    /// new subscription was created (idempotent re-subscribe).
    /// </summary>
    public bool AlreadyExisted { get; set; }
}