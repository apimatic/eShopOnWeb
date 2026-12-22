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

    public SubscriptionDto Subscription { get; set; } = new();

    /// <summary>
    /// false when the caller already had a subscription to the requested plan and
    /// the existing one was returned (idempotent re-subscribe).
    /// </summary>
    public bool WasCreated { get; set; }
}