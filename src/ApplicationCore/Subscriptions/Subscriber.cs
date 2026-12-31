namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The authenticated eShopOnWeb user who is subscribing.
/// </summary>
public sealed record Subscriber(string UserName, string Email);
