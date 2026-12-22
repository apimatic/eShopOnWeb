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

    /// <summary>The subscriber's subscription (newly created or the existing live one).</summary>
    public SubscriptionDto? Subscription { get; set; }

    /// <summary>Id of the Maxio customer this subscription belongs to.</summary>
    public long? CustomerId { get; set; }

    /// <summary>False when an existing live subscription to the same plan was returned (idempotent replay).</summary>
    public bool CreatedNew { get; set; }
}