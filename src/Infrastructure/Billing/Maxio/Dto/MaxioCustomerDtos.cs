using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Dto;

/// <summary>Wire shape of a Maxio customer. Field names follow the Maxio OpenAPI specification.</summary>
public class MaxioCustomer
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("first_name")]
    public string? FirstName { get; set; }

    [JsonPropertyName("last_name")]
    public string? LastName { get; set; }

    [JsonPropertyName("email")]
    public string? Email { get; set; }

    /// <summary>Unique application-side identifier; used by eShopOnWeb as the stable user reference.</summary>
    [JsonPropertyName("reference")]
    public string? Reference { get; set; }
}

/// <summary>Response envelope for customer endpoints ({ "customer": { ... } }).</summary>
public class MaxioCustomerEnvelope
{
    [JsonPropertyName("customer")]
    public MaxioCustomer? Customer { get; set; }
}

/// <summary>Request body for POST /customers.json (Create-Customer-Request).</summary>
public class MaxioCreateCustomerRequest
{
    [JsonPropertyName("customer")]
    public required MaxioCreateCustomer Customer { get; init; }
}

/// <summary>Customer attributes accepted by POST /customers.json (Create-Customer schema).</summary>
public class MaxioCreateCustomer
{
    [JsonPropertyName("reference")]
    public required string Reference { get; init; }

    [JsonPropertyName("first_name")]
    public required string FirstName { get; init; }

    [JsonPropertyName("last_name")]
    public required string LastName { get; init; }

    [JsonPropertyName("email")]
    public required string Email { get; init; }
}