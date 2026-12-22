namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

/// <summary>
/// Outcome of a subscribe request.
/// </summary>
/// <param name="Subscription">The subscription that is now in effect for the user.</param>
/// <param name="WasCreated">
/// <c>true</c> when a new subscription was created by this call;
/// <c>false</c> when an existing live subscription was returned (idempotent re-subscribe).
/// </param>
public record UserSubscriptionResult(UserSubscriptionInfo Subscription, bool WasCreated);