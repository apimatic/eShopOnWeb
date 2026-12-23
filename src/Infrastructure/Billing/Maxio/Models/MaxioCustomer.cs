using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Models;

/// <summary>Spec schema <c>Customer-Response</c>.</summary>
public sealed class MaxioCustomerResponse
{
    [JsonPropertyName("customer")]
    public MaxioCustomer? Customer { get; set; }
}

/// <summary>Spec schema <c>Customer</c> (the subset this integration reads).</summary>
public sealed class MaxioCustomer
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("first_name")]
    public string? FirstName { get; set; }

    [JsonPropertyName("last_name")]
    public string? LastName { get; set; }

    [JsonPropertyName("email")]
    public string? Email { get; set; }

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }
}

/// <summary>Spec schema <c>Create-Customer-Request</c>.</summary>
public sealed class MaxioCreateCustomerRequest
{
    [JsonPropertyName("customer")]
    public required MaxioCreateCustomer Customer { get; set; }
}

/// <summary>Spec schema <c>Create-Customer</c> (required fields plus <c>reference</c>).</summary>
public sealed class MaxioCreateCustomer
{
    [JsonPropertyName("first_name")]
    public required string FirstName { get; set; }

    [JsonPropertyName("last_name")]
    public required string LastName { get; set; }

    [JsonPropertyName("email")]
    public required string Email { get; set; }

    /// <summary>Our identifier for the customer. Maxio enforces uniqueness of this value per site.</summary>
    [JsonPropertyName("reference")]
    public string? Reference { get; set; }
}
