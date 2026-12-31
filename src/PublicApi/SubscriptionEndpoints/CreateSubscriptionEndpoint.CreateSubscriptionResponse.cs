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

    /// <summary>Created, AlreadySubscribed or PendingConfirmation.</summary>
    public string Outcome { get; set; } = string.Empty;

    public SubscriptionPlanDto? Plan { get; set; }

    /// <summary>Null while confirmation is pending; GET api/my-subscriptions shows it once it is confirmed.</summary>
    public SubscriptionDto? Subscription { get; set; }
}
