namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The authenticated shopper on whose behalf a subscription is being opened.
/// </summary>
/// <param name="UserName">The shopper's eShopOnWeb user name - the same buyer key baskets and orders use.</param>
public sealed record Subscriber(string UserName, string Email, string? FirstName = null, string? LastName = null);

/// <summary>
/// Outcome of a subscribe request.
/// </summary>
/// <param name="Created">False when the shopper already held the subscription and it was returned unchanged.</param>
public sealed record SubscribeResult(BillingSubscription Subscription, bool Created);
