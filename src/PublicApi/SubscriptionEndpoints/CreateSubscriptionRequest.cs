namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
    public string? ProductHandle { get; set; }

    public string ResolvePlanHandle()
    {
        if (!string.IsNullOrWhiteSpace(PlanHandle))
        {
            return PlanHandle.Trim();
        }

        return ProductHandle?.Trim() ?? string.Empty;
    }
}
