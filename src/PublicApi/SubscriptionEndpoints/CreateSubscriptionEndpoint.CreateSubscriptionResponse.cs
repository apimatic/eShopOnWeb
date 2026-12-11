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

    /// <summary><c>created</c>, <c>already_subscribed</c> or <c>pending_confirmation</c>.</summary>
    public string Status { get; set; } = string.Empty;

    public string PlanHandle { get; set; } = string.Empty;

    /// <summary>Reference this request was made under (stored on the Maxio subscription when it was created here).</summary>
    public string? SubscriptionReference { get; set; }

    public string? Message { get; set; }

    /// <summary>The subscription as held by Maxio; null while <see cref="Status"/> is <c>pending_confirmation</c>.</summary>
    public SubscriptionDto? Subscription { get; set; }
}
