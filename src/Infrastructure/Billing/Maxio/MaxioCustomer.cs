namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public sealed record MaxioCustomer(
    long Id,
    string? FirstName,
    string? LastName,
    string? Email,
    string? Reference);
