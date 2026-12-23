namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user on whose behalf a billing operation runs.
/// </summary>
/// <param name="UserName">Stable user identifier, the same one baskets and orders use as their buyer id.</param>
/// <param name="Email">Address the billing system uses to contact the user.</param>
public record Subscriber(string UserName, string Email);
