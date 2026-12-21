namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public CreateSubscriptionResponse()
    {
    }

    /// <summary>True when an existing subscription was returned instead of creating a new one.</summary>
    public bool AlreadyExisted { get; set; }

    public SubscriptionDto Subscription { get; set; } = new();
}
