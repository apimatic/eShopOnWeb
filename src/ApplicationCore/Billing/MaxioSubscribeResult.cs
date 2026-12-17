namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public class MaxioSubscribeResult
{
    public MaxioSubscriptionInfo Subscription { get; init; } = new();
    public bool AlreadySubscribed { get; init; }
}
