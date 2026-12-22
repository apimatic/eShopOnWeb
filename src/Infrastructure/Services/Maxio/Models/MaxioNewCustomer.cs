namespace Microsoft.eShopWeb.Infrastructure.Services.Maxio.Models;

/// <summary>
/// Request body model for POST /customers.json (spec: components/schemas/Create-Customer.yaml).
/// Serialized as { "customer": { ... } } with snake_case property names.
/// </summary>
public class MaxioNewCustomer
{
    public string FirstName { get; set; } = string.Empty;

    public string LastName { get; set; } = string.Empty;

    public string Email { get; set; } = string.Empty;

    /// <summary>Unique identifier from eShopOnWeb (the app user id). Must be unique per Maxio.</summary>
    public string Reference { get; set; } = string.Empty;
}