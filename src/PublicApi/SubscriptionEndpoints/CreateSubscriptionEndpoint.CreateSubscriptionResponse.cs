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
    /// "created", "existing" when the shopper already had this subscription, or "pending" when billing has not
    /// confirmed it yet and it will appear in GET api/my-subscriptions once it does.
    /// </summary>
    public string Status { get; set; } = string.Empty;
    public SubscriptionPlanDto? Plan { get; set; }
    /// <summary>Null only while the status is "pending".</summary>
    public SubscriptionDto? Subscription { get; set; }
}
