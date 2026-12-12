using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionResponse : BaseResponse
{
    public const string StatusCreated = "created";
    public const string StatusAlreadySubscribed = "already_subscribed";
    public const string StatusPending = "pending";

    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public CreateSubscriptionResponse()
    {
    }

    /// <summary><c>created</c>, <c>already_subscribed</c>, or <c>pending</c> (being confirmed with the billing provider).</summary>
    public string Status { get; set; } = string.Empty;

    public string PlanHandle { get; set; } = string.Empty;

    /// <summary>The subscription as the billing provider reports it; null while <see cref="Status"/> is <c>pending</c>.</summary>
    public SubscriptionDto? Subscription { get; set; }

    public string? Message { get; set; }
}
