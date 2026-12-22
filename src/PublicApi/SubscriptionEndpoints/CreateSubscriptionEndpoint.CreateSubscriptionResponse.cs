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
    /// The subscription the user is now enrolled in (newly created or, when the request
    /// was a duplicate, the existing one).
    /// </summary>
    public SubscriptionDto Subscription { get; set; } = new SubscriptionDto();
}