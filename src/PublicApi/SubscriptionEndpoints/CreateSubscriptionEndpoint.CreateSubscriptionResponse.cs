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

    /// <summary>"Created", "AlreadySubscribed", or "Processing" when the result is not known yet.</summary>
    public string Outcome { get; set; } = string.Empty;

    /// <summary>Null only while the outcome is "Processing".</summary>
    public SubscriptionDto? Subscription { get; set; }
}
