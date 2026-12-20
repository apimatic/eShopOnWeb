using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeResponse : BaseResponse
{
    public SubscribeResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscribeResponse()
    {
    }

    /// <summary>True when a new Maxio subscription was created by this request.</summary>
    public bool Created { get; set; }

    public SubscriptionDto Subscription { get; set; } = new();
}
