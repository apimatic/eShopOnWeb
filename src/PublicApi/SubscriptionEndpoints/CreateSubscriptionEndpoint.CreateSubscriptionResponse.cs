using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionResponse : BaseResponse
{
    public const string StatusCreated = "created";
    public const string StatusAlreadySubscribed = "already_subscribed";
    public const string StatusPendingConfirmation = "pending_confirmation";

    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public CreateSubscriptionResponse()
    {
    }

    /// <summary><c>created</c>, <c>already_subscribed</c>, or <c>pending_confirmation</c>.</summary>
    public string Status { get; set; } = string.Empty;

    public SubscriptionDto Subscription { get; set; } = new();
}
