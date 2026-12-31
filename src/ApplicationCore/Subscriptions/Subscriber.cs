namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The signed-in shopper on whose behalf billing operations run.
/// </summary>
public record Subscriber(string UserName, string Email);
