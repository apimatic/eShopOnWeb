namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
    public string? ProductHandle { get; set; }
    public string? Handle { get; set; }
    public string? Plan { get; set; }
    public string? Product { get; set; }

    public string? GetRequestedPlanHandle()
    {
        if (!string.IsNullOrWhiteSpace(PlanHandle))
        {
            return PlanHandle;
        }

        if (!string.IsNullOrWhiteSpace(ProductHandle))
        {
            return ProductHandle;
        }

        if (!string.IsNullOrWhiteSpace(Handle))
        {
            return Handle;
        }

        if (!string.IsNullOrWhiteSpace(Plan))
        {
            return Plan;
        }

        return string.IsNullOrWhiteSpace(Product) ? null : Product;
    }
}
