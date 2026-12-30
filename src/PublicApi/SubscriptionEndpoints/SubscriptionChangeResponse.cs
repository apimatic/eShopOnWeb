using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Answer of switch and cancel.</summary>
public class SubscriptionChangeResponse : BaseResponse
{
    public SubscriptionChangeResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscriptionChangeResponse()
    {
    }

    public SubscriptionDto? Subscription { get; set; }

    /// <summary>True when this request changed the subscription; false when it was already in the requested state.</summary>
    public bool Changed { get; set; }
}
