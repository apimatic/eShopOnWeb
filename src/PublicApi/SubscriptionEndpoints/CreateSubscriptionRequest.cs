using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
    public string? ProductHandle { get; set; }

    [JsonPropertyName("plan_handle")]
    public string? PlanHandleSnakeCase { get; set; }

    [JsonPropertyName("product_handle")]
    public string? ProductHandleSnakeCase { get; set; }

    public string GetPlanHandle()
    {
        if (!string.IsNullOrWhiteSpace(PlanHandle))
        {
            return PlanHandle.Trim();
        }

        if (!string.IsNullOrWhiteSpace(ProductHandle))
        {
            return ProductHandle.Trim();
        }

        if (!string.IsNullOrWhiteSpace(PlanHandleSnakeCase))
        {
            return PlanHandleSnakeCase.Trim();
        }

        if (!string.IsNullOrWhiteSpace(ProductHandleSnakeCase))
        {
            return ProductHandleSnakeCase.Trim();
        }

        return string.Empty;
    }
}
