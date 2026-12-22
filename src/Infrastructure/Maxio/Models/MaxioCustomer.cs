using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Maxio.Models;

/// <summary>
/// Wire shape of a Maxio customer. Doubles as the create-customer request body
/// (null properties are omitted on write); only first_name, last_name and email
/// are required by the spec, and <see cref="Reference"/> is the unique
/// application-side identifier used for idempotency.
/// </summary>
public class MaxioCustomer
{
    /// <summary>System-assigned id. Nullable so it is omitted from create requests.</summary>
    [JsonPropertyName("id")]
    public long? Id { get; set; }

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("first_name")]
    public string? FirstName { get; set; }

    [JsonPropertyName("last_name")]
    public string? LastName { get; set; }

    [JsonPropertyName("email")]
    public string? Email { get; set; }

    [JsonPropertyName("organization")]
    public string? Organization { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }
}