using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId) { }

    public CreateSubscriptionResponse() { }

    public SubscriptionDto Subscription { get; set; } = default!;

    /// <summary>False when an identical prior request was reconciled instead.</summary>
    public bool Created { get; set; }
}
