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

    /// <summary>The subscription that is now in effect for the user.</summary>
    public SubscriptionDto Subscription { get; set; } = new();

    /// <summary>
    /// True when this call created the subscription; false when the user already held an
    /// active enrollment for the same plan and it was returned unchanged (the operation is
    /// idempotent — a double-click never creates two customers or two subscriptions).
    /// </summary>
    public bool IsNew { get; set; }

    /// <summary>The Maxio customer record backing the user's subscriptions.</summary>
    public CustomerDto Customer { get; set; } = new();
}