namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
    public string? ProductHandle { get; set; }
    public string? Handle { get; set; }
    public int? PlanId { get; set; }
    public int? ProductId { get; set; }
    public int? Id { get; set; }

    public string? ResolvePlanHandle()
    {
        if (!string.IsNullOrWhiteSpace(PlanHandle))
        {
            return PlanHandle;
        }

        if (!string.IsNullOrWhiteSpace(ProductHandle))
        {
            return ProductHandle;
        }

        return string.IsNullOrWhiteSpace(Handle) ? null : Handle;
    }

    public int? ResolvePlanId()
    {
        return PlanId ?? ProductId ?? Id;
    }
}
