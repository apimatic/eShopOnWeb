namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user a billing customer represents.
/// </summary>
/// <param name="Reference">Stable, unique identifier of the user within eShopOnWeb.</param>
public record Subscriber(string Reference, string Email, string FirstName, string LastName);
