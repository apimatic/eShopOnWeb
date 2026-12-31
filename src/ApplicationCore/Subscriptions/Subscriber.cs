namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user being billed.
/// </summary>
/// <param name="Reference">Stable identifier of the user in this application; used to find the matching billing customer.</param>
/// <param name="Email">The user's email address.</param>
public record Subscriber(string Reference, string Email);
