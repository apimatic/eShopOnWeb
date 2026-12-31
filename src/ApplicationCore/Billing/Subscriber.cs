namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The shop user a subscription is billed to.
/// </summary>
/// <param name="UserName">The user's sign-in name; the stable identity that is mapped to a billing customer.</param>
public record Subscriber(string UserName, string Email);
