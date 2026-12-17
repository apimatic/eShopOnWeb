using System.Linq;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    public string? ProductHandle { get; set; }

    public string? PlanHandle { get; set; }

    public string? Handle { get; set; }

    public string? Plan { get; set; }

    [JsonPropertyName("product_handle")]
    public string? ProductHandleSnakeCase { get; set; }

    [JsonPropertyName("plan_handle")]
    public string? PlanHandleSnakeCase { get; set; }

    public int? ProductId { get; set; }

    public int? PlanId { get; set; }

    public string? ResolveProductHandle()
    {
        return new[]
            {
                ProductHandle,
                PlanHandle,
                Handle,
                Plan,
                ProductHandleSnakeCase,
                PlanHandleSnakeCase
            }
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
            ?.Trim();
    }

    public int? ResolveProductId()
    {
        return ProductId ?? PlanId;
    }
}
