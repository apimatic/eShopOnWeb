namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user a billing operation is performed for. Always derived from the
/// authenticated identity, never from client input.
/// </summary>
public record Subscriber(string UserName, string Email);
