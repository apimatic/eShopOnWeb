namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Outcome of a subscribe operation.
/// </summary>
/// <param name="Subscription">The subscription that is now in place for the user.</param>
/// <param name="Created">
/// True when a new subscription was created; false when an existing subscription to the same
/// plan was found and returned (the operation is idempotent).
/// </param>
public sealed record MaxioSubscribeResult(MaxioSubscription Subscription, bool Created);