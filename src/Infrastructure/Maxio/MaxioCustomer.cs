using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// A Maxio customer. <see cref="Reference"/> is the app-supplied external key eShopOnWeb uses to
/// make customer creation idempotent: the eShopOnWeb user is looked up by reference before a
/// customer is ever created.
/// </summary>
public class MaxioCustomer
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("reference")]
    public string? Reference { get; set; }

    [JsonPropertyName("email")]
    public string? Email { get; set; }

    [JsonPropertyName("first_name")]
    public string? FirstName { get; set; }

    [JsonPropertyName("last_name")]
    public string? LastName { get; set; }

    /// <summary>Maxio's canonical customer identifier (the "cus_..." id).</summary>
    [JsonPropertyName("maxioid")]
    public string? MaxioId { get; set; }

    [JsonPropertyName("state")]
    public string? State { get; set; }
}