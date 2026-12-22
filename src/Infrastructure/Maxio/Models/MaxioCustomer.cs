using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Maxio.Models;

/// <summary>
/// Mirrors the Customer schema of the Maxio OpenAPI specification.
/// </summary>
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

    [JsonPropertyName("organization")]
    public string? Organization { get; set; }

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }
}

/// <summary>
/// Mirrors the Customer-Response wrapper ({"customer": {...}}).
/// </summary>
public sealed class MaxioCustomerResponse
{
    [JsonPropertyName("customer")]
    public MaxioCustomer Customer { get; set; } = new();
}

/// <summary>
/// Mirrors the Create-Customer request body ({"customer": {...}}). The spec requires
/// first_name, last_name and email.
/// </summary>
public sealed class MaxioCreateCustomerRequest
{
    [JsonPropertyName("customer")]
    public MaxioCustomerCreatePayload Customer { get; set; } = new();
}

public sealed class MaxioCustomerCreatePayload
{
    [JsonPropertyName("first_name")]
    public string FirstName { get; set; } = string.Empty;

    [JsonPropertyName("last_name")]
    public string LastName { get; set; } = string.Empty;

    [JsonPropertyName("email")]
    public string Email { get; set; } = string.Empty;

    /// <summary>
    /// App-provided stable identifier used to make customer creation idempotent
    /// (looked up via GET /customers/lookup.json).
    /// </summary>
    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("cc_emails")]
    public string? CcEmails { get; set; }

    [JsonPropertyName("organization")]
    public string? Organization { get; set; }
}