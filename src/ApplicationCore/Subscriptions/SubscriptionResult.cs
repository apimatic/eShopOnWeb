namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// Outcome of a subscribe operation.
/// </summary>
/// <param name="Subscription">The subscription that is now in effect for the user.</param>
/// <param name="Created">
/// <c>true</c> when a new subscription was created; <c>false</c> when an existing,
/// non-terminal subscription for the same plan was returned instead (idempotent replay).
/// </param>
public record SubscriptionResult(Subscription Subscription, bool Created);