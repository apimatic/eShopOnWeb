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

    /// <summary>True when the caller already had this subscription, in which case nothing was created.</summary>
    public bool AlreadySubscribed { get; set; }

    public SubscriptionDto Subscription { get; set; } = new SubscriptionDto();
}
