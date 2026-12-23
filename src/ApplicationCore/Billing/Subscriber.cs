namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The authenticated shopper on whose behalf billing calls are made. <see cref="BuyerId"/> is the same
/// identity the store already keys baskets and orders on (the user name).
/// </summary>
public sealed record Subscriber(string BuyerId, string Email);
