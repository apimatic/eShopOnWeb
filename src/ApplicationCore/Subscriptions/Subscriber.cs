namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user, described the way the billing system needs to know them.
/// </summary>
/// <param name="Reference">Stable, unique key that links the eShopOnWeb user to their billing customer.</param>
public record Subscriber(string Reference, string Email, string FirstName, string LastName);
