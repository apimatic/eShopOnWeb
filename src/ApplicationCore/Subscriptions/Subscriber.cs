namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user as seen by billing.
/// </summary>
/// <param name="Reference">Stable, unique identifier of the user in eShopOnWeb. Links the user to the billing customer.</param>
public record Subscriber(string Reference, string Email, string FirstName, string LastName);
