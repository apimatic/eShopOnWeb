namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed record SubscribeResult
{
    public SubscriptionDetails Subscription { get; init; } = new();
    public bool AlreadySubscribed { get; init; }
}
