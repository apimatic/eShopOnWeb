namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>Result of a subscribe request.</summary>
/// <param name="Subscription">The subscription; null only when <paramref name="Outcome"/> is <see cref="SubscribeOutcome.PendingConfirmation"/>.</param>
public sealed record SubscribeResult(SubscribeOutcome Outcome, BillingSubscription? Subscription, string? SubscriptionReference);
