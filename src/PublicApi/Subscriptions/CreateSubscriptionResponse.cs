namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class CreateSubscriptionResponse : BaseResponse
{
    /// <summary>The subscription after the operation (plan, price, state, next billing date).</summary>
    public MySubscriptionDto Subscription { get; set; } = default!;

    /// <summary>True when an existing live subscription was returned instead of creating a new one.</summary>
    public bool AlreadySubscribed { get; set; }

    /// <summary>The Maxio customer id backing the eShopOnWeb user.</summary>
    public long MaxioCustomerId { get; set; }
}