namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// The details of an eShop user needed to open a billing customer.
/// </summary>
public record SubscriberProfile(string UserName, string Email, string FirstName, string LastName);
