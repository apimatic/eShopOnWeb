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

    /// <summary>
    /// True when a new subscription was created. False when an existing live
    /// subscription was returned, making repeated submissions idempotent.
    /// </summary>
    public bool Created { get; set; }

    public bool AlreadySubscribed => !Created;

    public SubscriptionDto Subscription { get; set; } = new();
}
