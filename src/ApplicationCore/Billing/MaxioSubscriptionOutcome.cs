namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Result of a subscribe operation. <paramref name="Created"/> is false when the caller
/// was already subscribed to the requested plan and the existing subscription was returned.
/// </summary>
public sealed record MaxioSubscriptionOutcome(
    MaxioSubscription Subscription,
    bool Created);