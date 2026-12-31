namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The authenticated eShopOnWeb user who is subscribing.
/// </summary>
public record SubscriberIdentity(string UserName, string Email);
