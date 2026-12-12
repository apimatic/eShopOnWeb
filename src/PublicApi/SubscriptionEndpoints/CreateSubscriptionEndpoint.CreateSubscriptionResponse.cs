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

    /// <summary><c>created</c>, <c>existing</c> (already subscribed — nothing new was created) or <c>pending</c> (confirm via GET /api/my-subscriptions).</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>The reference this subscription carries at Maxio.</summary>
    public string SubscriptionReference { get; set; } = string.Empty;

    /// <summary>The subscription; null only when <see cref="Status"/> is <c>pending</c>.</summary>
    public SubscriptionDto? Subscription { get; set; }
}
