using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
    public string? ProductHandle { get; set; }
    public string? Handle { get; set; }
    public string? Plan { get; set; }
    public string? Product { get; set; }
    public string? PricePointHandle { get; set; }
    public string? ProductPricePointHandle { get; set; }
    public int? PricePointId { get; set; }
    public int? ProductPricePointId { get; set; }
    public string? IdempotencyKey { get; set; }

    [JsonIgnore]
    public string? UserName { get; set; }

    [JsonIgnore]
    public System.Threading.CancellationToken CancellationToken { get; set; }

    public string? ResolvePlanHandle()
    {
        if (!string.IsNullOrWhiteSpace(PlanHandle)) return PlanHandle;
        if (!string.IsNullOrWhiteSpace(ProductHandle)) return ProductHandle;
        if (!string.IsNullOrWhiteSpace(Handle)) return Handle;
        if (!string.IsNullOrWhiteSpace(Plan)) return Plan;
        return Product;
    }

    public string? ResolvePricePointHandle()
    {
        return !string.IsNullOrWhiteSpace(PricePointHandle) ? PricePointHandle : ProductPricePointHandle;
    }

    public int? ResolvePricePointId()
    {
        return PricePointId ?? ProductPricePointId;
    }
}
