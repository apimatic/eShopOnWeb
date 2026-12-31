namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The eShopOnWeb user a subscription belongs to.
/// </summary>
/// <param name="Key">Canonical (case-insensitive) identity of the user; the same user always yields the same key.</param>
/// <param name="Email">Address the billing system uses for invoices.</param>
public record Subscriber(string Key, string Email);
