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

    /// <summary>
    /// The confirmed subscription: plan, price, state and next-billing-date as Maxio
    /// (the billing system of record) reports them.
    /// </summary>
    public SubscriptionDto Subscription { get; set; } = new();
}