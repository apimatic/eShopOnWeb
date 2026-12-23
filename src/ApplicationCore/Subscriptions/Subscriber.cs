namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user on whose behalf a subscription operation runs.
/// </summary>
/// <param name="BuyerId">
/// The canonical user name - the same identity baskets and orders are keyed on. It is used as the
/// customer reference at the billing provider, so it must be stable for the lifetime of the account.
/// </param>
/// <param name="Email">Where the billing provider sends invoices and receipts.</param>
public sealed record Subscriber(string BuyerId, string Email);

/// <summary>
/// Outcome of a subscribe request.
/// </summary>
/// <param name="Subscription">The shopper's subscription to the requested plan.</param>
/// <param name="Created">
/// True when this request created the subscription; false when the shopper was already subscribed
/// and the existing subscription is returned unchanged.
/// </param>
public sealed record SubscribeResult(CustomerSubscription Subscription, bool Created);
