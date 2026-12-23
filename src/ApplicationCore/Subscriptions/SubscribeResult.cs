namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// Outcome of a subscribe request.
/// </summary>
/// <param name="Subscription">The shopper's subscription to the requested plan.</param>
/// <param name="Created">
/// <c>true</c> when this request enrolled the shopper; <c>false</c> when the shopper already held an ongoing
/// subscription to the plan and that one is returned instead (a repeated or concurrent request).
/// </param>
public sealed record SubscribeResult(Subscription Subscription, bool Created);
