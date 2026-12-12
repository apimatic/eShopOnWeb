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

    /// <summary>
    /// <c>created</c> — subscribed by this request; <c>already_subscribed</c> — the shopper already had this
    /// subscription (e.g. a repeated click), nothing new was created; <c>pending_confirmation</c> — the billing
    /// system may have created it but did not confirm yet; check <c>GET /api/my-subscriptions</c> shortly.
    /// </summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>Reference of the subscription in the billing system.</summary>
    public string? SubscriptionReference { get; set; }

    public SubscriptionDto? Subscription { get; set; }
}
