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

    /// <summary>The subscription the user is now enrolled in.</summary>
    public SubscriptionDto Subscription { get; set; } = new SubscriptionDto();

    /// <summary>
    /// True when a new subscription was created by this call. False when the user
    /// was already enrolled in the plan and the existing subscription is returned
    /// (the operation is idempotent).
    /// </summary>
    public bool Created { get; set; }
}