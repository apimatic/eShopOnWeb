namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user on whose behalf billing operations are performed.
/// </summary>
/// <param name="UserName">The user's unique, stable login name.</param>
/// <param name="Email">Where billing correspondence is sent.</param>
public record Subscriber(string UserName, string Email);
