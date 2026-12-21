using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Maxio.WireModels;

// Shapes below mirror maxio-spec/maxio/components/schemas/Create-Customer-Request.yaml,
// Create-Customer.yaml, Customer-Response.yaml and Customer.yaml.

public sealed class CreateCustomerRequest
{
    [JsonPropertyName("customer")]
    public CreateCustomerBody Customer { get; set; } = new();
}

public sealed class CreateCustomerBody
{
    [JsonPropertyName("first_name")]
    public string FirstName { get; set; } = string.Empty;

    [JsonPropertyName("last_name")]
    public string LastName { get; set; } = string.Empty;

    [JsonPropertyName("email")]
    public string Email { get; set; } = string.Empty;

    /// <summary>Unique identifier from the eShopOnWeb application.</summary>
    [JsonPropertyName("reference")]
    public string Reference { get; set; } = string.Empty;
}

public sealed class CustomerResponse
{
    [JsonPropertyName("customer")]
    public Customer? Customer { get; set; }
}

public sealed class Customer
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("email")]
    public string? Email { get; set; }

    [JsonPropertyName("first_name")]
    public string? FirstName { get; set; }

    [JsonPropertyName("last_name")]
    public string? LastName { get; set; }
}
