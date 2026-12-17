namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public sealed record MaxioCustomerCreateRequest(
    string FirstName,
    string LastName,
    string Email,
    string Reference);
