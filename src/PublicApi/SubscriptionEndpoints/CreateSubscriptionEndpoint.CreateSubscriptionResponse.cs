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

    /// <summary><c>Created</c>, <c>AlreadySubscribed</c> or <c>AwaitingConfirmation</c>.</summary>
    public string Status { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;

    /// <summary>Null while the status is <c>AwaitingConfirmation</c>.</summary>
    public SubscriptionDto? Subscription { get; set; }
}
