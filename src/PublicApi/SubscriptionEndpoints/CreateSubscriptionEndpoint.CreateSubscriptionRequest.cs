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
    public string? ProductHandleSnake { get; set; }

    [JsonPropertyName("plan_handle")]
    public string? PlanHandleSnake { get; set; }

    [JsonIgnore]
    public string? UserIdentity { get; set; }

    public string? ResolveProductHandle()
    {
        return new[] { ProductHandle, PlanHandle, Handle, Plan, ProductHandleSnake, PlanHandleSnake }
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
            ?.Trim();
    }
}
