using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Answer to a subscribe, switch or cancel.</summary>
public class SubscriptionChangeResponse : BaseResponse
{
    public SubscriptionChangeResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscriptionChangeResponse()
    {
    }

    public SubscriptionDto Subscription { get; set; } = new();

    /// <summary>False when the subscription was already in the requested state and nothing was changed.</summary>
    public bool Changed { get; set; }
}
