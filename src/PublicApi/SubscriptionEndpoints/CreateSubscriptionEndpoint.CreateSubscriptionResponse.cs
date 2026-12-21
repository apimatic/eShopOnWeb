using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse() { }
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId) { }

    /// <summary>False when an existing enrollment was returned for a repeated request.</summary>
    public bool Created { get; set; }

    public SubscriptionDto Subscription { get; set; } = new();
}
