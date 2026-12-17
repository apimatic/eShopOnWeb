namespace Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;

public sealed record SubscribeOutcome
{
    public SubscriptionSummaryDto Subscription { get; init; } = new();
    public bool Created { get; init; }
}
