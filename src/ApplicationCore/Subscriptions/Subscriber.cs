namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The shop user a subscription is billed to.
/// </summary>
/// <param name="Key">
/// Stable, case-insensitive identity of the user. Billing references are derived from it, so it must not
/// change between logins.
/// </param>
/// <param name="Email">Address the billing system contacts the user on.</param>
public record Subscriber(string Key, string Email);
