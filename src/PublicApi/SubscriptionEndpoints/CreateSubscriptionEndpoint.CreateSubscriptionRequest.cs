using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
    public string? ProductHandle { get; set; }
    public string? Plan { get; set; }
    public string? Handle { get; set; }

    [JsonPropertyName("plan_handle")]
    public string? PlanHandleSnakeCase { get; set; }

    [JsonPropertyName("product_handle")]
    public string? ProductHandleSnakeCase { get; set; }

    public string ResolvePlanHandle()
    {
        return FirstNonEmpty(PlanHandle, ProductHandle, Plan, Handle, PlanHandleSnakeCase, ProductHandleSnakeCase);
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }
        return string.Empty;
    }
}
