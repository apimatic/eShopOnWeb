namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The eShopOnWeb user a subscription belongs to. <paramref name="UserName"/> is the same stable
/// identity baskets and orders use as their buyer id.
/// </summary>
public record Subscriber(string UserName, string Email);
