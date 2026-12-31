namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The authenticated eShopOnWeb user who owns subscriptions.
/// </summary>
public record Subscriber(string UserName, string Email);
