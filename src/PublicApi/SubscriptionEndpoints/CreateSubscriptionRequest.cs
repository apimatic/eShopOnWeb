namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
    public string? ProductHandle { get; set; }
    public string? Handle { get; set; }
    public string? Plan { get; set; }

    public string? ResolvePlanHandle()
    {
        if (!string.IsNullOrWhiteSpace(PlanHandle))
        {
            return PlanHandle.Trim();
        }

        if (!string.IsNullOrWhiteSpace(ProductHandle))
        {
            return ProductHandle.Trim();
        }

        if (!string.IsNullOrWhiteSpace(Handle))
        {
            return Handle.Trim();
        }

        if (!string.IsNullOrWhiteSpace(Plan))
        {
            return Plan.Trim();
        }

        return null;
    }
}
