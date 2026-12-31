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

    /// <summary>"subscribed", "already_subscribed" or "pending_confirmation".</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>Null while the status is "pending_confirmation".</summary>
    public SubscriptionDto? Subscription { get; set; }
}
