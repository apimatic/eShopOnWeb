namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public sealed record BillingCustomer(
    string UserId,
    string Reference,
    string FirstName,
    string LastName,
    string Email);
