namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user a subscription is billed to.
/// </summary>
public record Subscriber(string UserName, string Email);
