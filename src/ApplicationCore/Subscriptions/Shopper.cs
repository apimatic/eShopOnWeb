namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>The eShopOnWeb user as the billing system needs to know them.</summary>
/// <param name="UserId">Application user id. Safe to log.</param>
/// <param name="Reference">Stable key linking this user to their billing customer.</param>
public record Shopper(string UserId, string Reference, string Email, string FirstName, string LastName);
