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
    /// "Created", "AlreadySubscribed" or "Pending"
    /// </summary>
    public string Status { get; set; } = string.Empty;

    public string Message { get; set; } = string.Empty;

    /// <summary>
    /// Null while the status is "Pending"
    /// </summary>
    public SubscriptionDto? Subscription { get; set; }
}
