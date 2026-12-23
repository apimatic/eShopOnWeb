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

    /// <summary>
    /// <c>created</c> — this request created the subscription (HTTP 201);
    /// <c>already_subscribed</c> — the shopper already had it, nothing was created (HTTP 200);
    /// <c>pending</c> — the enrollment is not confirmed yet (HTTP 202): repeat the request or read
    /// <c>api/my-subscriptions</c> shortly. It never means the subscription failed.
    /// </summary>
    public string Status { get; set; } = string.Empty;

    public string PlanHandle { get; set; } = string.Empty;

    /// <summary>The subscription as the billing provider holds it; null while <see cref="Status"/> is <c>pending</c>.</summary>
    public SubscriptionDto? Subscription { get; set; }

    public string? Message { get; set; }
}
