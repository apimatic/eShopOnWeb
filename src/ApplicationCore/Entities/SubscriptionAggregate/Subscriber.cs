namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>The authenticated shopper on whose behalf a subscription operation runs.</summary>
/// <param name="BuyerId">The shopper's stable identity (user name), as used for baskets and orders.</param>
/// <param name="Email">Contact e-mail for billing.</param>
/// <param name="FirstName">Optional; a placeholder is derived when the shopper has no name on file.</param>
/// <param name="LastName">Optional; a placeholder is derived when the shopper has no name on file.</param>
public sealed record Subscriber(string BuyerId, string Email, string? FirstName = null, string? LastName = null);

/// <summary>Outcome of a subscribe request.</summary>
/// <param name="Subscription">The shopper's current subscription to the requested plan.</param>
/// <param name="Created">False when the shopper was already subscribed and no new subscription was created.</param>
public sealed record SubscribeResult(PlanSubscription Subscription, bool Created);
