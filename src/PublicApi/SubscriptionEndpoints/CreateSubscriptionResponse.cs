using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse()
    {
    }

    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    /// <summary>True only when this request created a new Maxio subscription.</summary>
    public bool CreatedNew { get; set; }

    public UserSubscriptionDto Subscription { get; set; } = new();
}
