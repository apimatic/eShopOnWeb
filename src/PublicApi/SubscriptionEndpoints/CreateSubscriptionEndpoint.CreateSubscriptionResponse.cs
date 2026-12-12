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
    /// False when the shopper already had this subscription (e.g. a double-click): the existing one is
    /// returned and nothing new was created.
    /// </summary>
    public bool Created { get; set; }

    public SubscriptionDto Subscription { get; set; } = new();
}
