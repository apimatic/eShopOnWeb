namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The shopper on whose behalf billing operations run.
/// </summary>
/// <param name="UserName">The unique, immutable login name; it is the key that links the shopper to the billing system.</param>
/// <param name="Email">Where billing correspondence goes.</param>
public record Subscriber(string UserName, string Email);
