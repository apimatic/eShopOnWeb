using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>The subscription after a switch or cancel.</summary>
public class SubscriptionChangedResponse : BaseResponse
{
    public SubscriptionChangedResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscriptionChangedResponse()
    {
    }

    public SubscriptionDto Subscription { get; set; } = new();
}
