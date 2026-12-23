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

    public SubscriptionDto Subscription { get; set; } = new SubscriptionDto();

    /// <summary>
    /// True when the shopper already held a subscription to the plan: nothing was created or charged
    /// and <see cref="Subscription"/> is the existing one.
    /// </summary>
    public bool AlreadySubscribed { get; set; }
}
