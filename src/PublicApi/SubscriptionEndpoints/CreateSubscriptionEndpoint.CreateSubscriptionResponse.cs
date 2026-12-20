using System;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse() { }

    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId) { }

    public SubscriptionDto Subscription { get; set; } = new();

    /// <summary>False when an existing subscription was returned instead of a new one.</summary>
    public bool Created { get; set; }
}
