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

    /// <summary>Created, AlreadySubscribed or Pending.</summary>
    public string Result { get; set; } = string.Empty;

    /// <summary>Null only while the result is Pending.</summary>
    public SubscriptionDto? Subscription { get; set; }
}
