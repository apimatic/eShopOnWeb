using System;
using System.Linq;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    [JsonPropertyName("productHandle")]
    public string? ProductHandle { get; set; }

    [JsonPropertyName("planHandle")]
    public string? PlanHandle { get; set; }

    [JsonPropertyName("handle")]
    public string? Handle { get; set; }

    [JsonPropertyName("plan")]
    public string? Plan { get; set; }

    [JsonPropertyName("product_handle")]
    public string? ProductHandleSnakeCase { get; set; }

    public string? ResolveProductHandle()
    {
        var candidate = new[] { ProductHandle, PlanHandle, Handle, Plan, ProductHandleSnakeCase }
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        return candidate?.Trim();
    }
}
