using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Models;

/// <summary>
/// A Maxio customer. Field subset of the "Customer" schema in the Maxio
/// OpenAPI specification.
/// The eShopOnWeb user id is stored in <see cref="Reference"/>, which Maxio
/// keeps unique per site and supports exact-match lookups for.
/// </summary>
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

    /// <summary>
    /// The unique reference value provided by the calling application
    /// (the eShopOnWeb user id in this integration).
    /// </summary>
    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; set; }
}