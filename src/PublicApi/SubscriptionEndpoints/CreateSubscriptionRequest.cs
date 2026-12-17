using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }

    public string? ProductHandle { get; set; }

    public string? Handle { get; set; }

    public string? Plan { get; set; }

    [JsonPropertyName("plan_handle")]
    public string? PlanHandleSnakeCase { get; set; }

    [JsonPropertyName("product_handle")]
    public string? ProductHandleSnakeCase { get; set; }

    [JsonIgnore]
    public string? UserName { get; set; }

    public string? ResolvePlanHandle()
    {
        return FirstNonEmpty(PlanHandle, ProductHandle, Handle, Plan, PlanHandleSnakeCase, ProductHandleSnakeCase);
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }
}
