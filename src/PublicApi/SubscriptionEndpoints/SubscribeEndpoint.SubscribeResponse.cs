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

    public UserSubscriptionDto Subscription { get; set; } = new();

    /// <summary>
    /// True when this call created a new subscription; false when an existing
    /// live subscription was returned (idempotent re-subscribe).
    /// </summary>
    public bool WasCreated { get; set; }
}