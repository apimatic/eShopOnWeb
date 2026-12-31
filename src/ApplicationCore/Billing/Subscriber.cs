namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The shopper a billing operation is performed for.
/// </summary>
/// <param name="UserName">The user's unique login name; the identity the billing customer is keyed on.</param>
/// <param name="Email">Where the billing system sends invoices.</param>
public record Subscriber(string UserName, string Email);
