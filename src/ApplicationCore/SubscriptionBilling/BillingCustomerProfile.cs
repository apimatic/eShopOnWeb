namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public sealed record BillingCustomerProfile(
    string Reference,
    string Email,
    string FirstName,
    string LastName);
