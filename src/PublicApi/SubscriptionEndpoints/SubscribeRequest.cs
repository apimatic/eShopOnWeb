using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    [JsonPropertyName("planHandle")]
    public string? PlanHandle { get; set; }

    [JsonPropertyName("plan_handle")]
    public string? PlanHandleSnake { get; set; }

    [JsonPropertyName("productHandle")]
    public string? ProductHandle { get; set; }

    [JsonPropertyName("product_handle")]
    public string? ProductHandleSnake { get; set; }

    [JsonPropertyName("plan")]
    public string? Plan { get; set; }

    [JsonPropertyName("product")]
    public string? Product { get; set; }

    [JsonPropertyName("handle")]
    public string? Handle { get; set; }

    public string? ResolvePlanHandle()
    {
        if (!string.IsNullOrWhiteSpace(PlanHandle)) return PlanHandle;
        if (!string.IsNullOrWhiteSpace(PlanHandleSnake)) return PlanHandleSnake;
        if (!string.IsNullOrWhiteSpace(ProductHandle)) return ProductHandle;
        if (!string.IsNullOrWhiteSpace(ProductHandleSnake)) return ProductHandleSnake;
        if (!string.IsNullOrWhiteSpace(Plan)) return Plan;
        if (!string.IsNullOrWhiteSpace(Product)) return Product;
        if (!string.IsNullOrWhiteSpace(Handle)) return Handle;
        return null;
    }
}
