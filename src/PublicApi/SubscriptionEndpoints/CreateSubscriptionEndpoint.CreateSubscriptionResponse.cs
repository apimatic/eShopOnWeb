namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>The subscription the shopper now holds.</summary>
public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse()
    {
    }

    public CreateSubscriptionResponse(System.Guid correlationId) : base(correlationId)
    {
    }

    public SubscriptionDto Subscription { get; set; } = new();
}