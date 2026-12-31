namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb shopper, as the billing system needs to see them.
/// </summary>
/// <param name="Reference">
/// Stable, unique key for the shopper. It is stored as the billing customer's reference and is the only
/// link between an eShopOnWeb account and its billing data.
/// </param>
public record Subscriber(string Reference, string Email, string FirstName, string LastName);
