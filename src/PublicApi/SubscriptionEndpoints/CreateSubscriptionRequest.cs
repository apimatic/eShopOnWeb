using System.Linq;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
    public string? ProductHandle { get; set; }
    public string? Handle { get; set; }
    public string? Plan { get; set; }

    [JsonPropertyName("plan_handle")]
    public string? PlanHandleSnake { get; set; }

    [JsonPropertyName("product_handle")]
    public string? ProductHandleSnake { get; set; }

    [JsonIgnore]
    public string? UserName { get; set; }

    [JsonIgnore]
    public string? IdempotencyKey { get; set; }

    public string? ResolvePlanHandle()
    {
        return new[]
        {
            PlanHandle,
            ProductHandle,
            Handle,
            Plan,
            PlanHandleSnake,
            ProductHandleSnake
        }.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    }
}
