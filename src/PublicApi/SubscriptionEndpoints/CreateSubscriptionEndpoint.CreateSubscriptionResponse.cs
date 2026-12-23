using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionResponse : BaseResponse
{
    public const string StatusCreated = "created";
    public const string StatusExisting = "existing";
    public const string StatusPending = "pending";

    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public CreateSubscriptionResponse()
    {
    }

    /// <summary>
    /// <c>created</c> - this request created the subscription (HTTP 201);
    /// <c>existing</c> - the caller was already subscribed to this plan and nothing was created (HTTP 200);
    /// <c>pending</c> - the outcome is not known yet; repeat the same request shortly (HTTP 202).
    /// </summary>
    public string Status { get; set; } = string.Empty;

    public string? Message { get; set; }

    public SubscriptionDto? Subscription { get; set; }
}
