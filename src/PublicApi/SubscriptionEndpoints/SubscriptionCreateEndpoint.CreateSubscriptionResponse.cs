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

    /// <summary>The resulting subscription (newly created, or the caller's existing open subscription for the plan).</summary>
    public SubscriptionDto Subscription { get; set; } = new();

    /// <summary>True when a new subscription was created; false when an existing one was reused (idempotent re-subscribe).</summary>
    public bool NewlyCreated { get; set; }

    /// <summary>Human-readable confirmation message.</summary>
    public string? Message { get; set; }
}