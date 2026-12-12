namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The eShopOnWeb shopper a subscription is for, as known to the application's identity store.
/// </summary>
/// <param name="UserName">The shopper's user name (stable for the life of the account).</param>
/// <param name="Email">The shopper's e-mail address.</param>
public sealed record Subscriber(string UserName, string Email)
{
    /// <summary>
    /// The reference that identifies this shopper as a customer in the billing system. Deterministic so a
    /// lookup by reference always finds the customer a previous request created — never change its shape.
    /// </summary>
    public string CustomerReference => $"eshop:{UserName}";
}
