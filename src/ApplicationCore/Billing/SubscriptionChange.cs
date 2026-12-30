namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Outcome of a subscription write.
/// </summary>
/// <param name="Subscription">The subscription in the state the write leaves it in.</param>
/// <param name="Changed">
/// False when the subscription was already in the requested state (a repeated request), so nothing
/// was sent to the billing system.
/// </param>
public sealed record SubscriptionChange(CustomerSubscription Subscription, bool Changed);
