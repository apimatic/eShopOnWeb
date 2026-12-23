namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The store user on whose behalf billing operations are performed.
/// </summary>
public record Subscriber(string UserName, string Email);
