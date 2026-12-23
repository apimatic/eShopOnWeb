using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Models;

/// <summary>Spec schema <c>Site-Response</c>.</summary>
public sealed class MaxioSiteResponse
{
    [JsonPropertyName("site")]
    public MaxioSite? Site { get; set; }
}

/// <summary>Spec schema <c>Site</c> (the subset this integration reads).</summary>
public sealed class MaxioSite
{
    [JsonPropertyName("id")]
    public long Id { get; set; }

    [JsonPropertyName("currency")]
    public string? Currency { get; set; }
}
