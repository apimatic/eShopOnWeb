namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public record SubscribeResult
{
    public SubscriptionSummary Subscription { get; init; } = new();

    public bool Created { get; init; }
}
