using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeResponse : BaseResponse
{
    public SubscribeResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscribeResponse()
    {
    }

    /// <summary>
    /// True when the user already had a current subscription to this plan and the
    /// existing subscription is returned. Repeating the same request is safe.
    /// </summary>
    public bool AlreadySubscribed { get; set; }

    public SubscriptionDto Subscription { get; set; }
}