namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    public string? ProductHandle { get; set; }
    public string? PlanHandle { get; set; }
    public string? Handle { get; set; }
    public string? Product { get; set; }
    public string? Plan { get; set; }
    public string? IdempotencyKey { get; set; }

    public string? ResolveProductHandle()
    {
        if (!string.IsNullOrWhiteSpace(ProductHandle))
        {
            return ProductHandle;
        }

        if (!string.IsNullOrWhiteSpace(PlanHandle))
        {
            return PlanHandle;
        }

        if (!string.IsNullOrWhiteSpace(Handle))
        {
            return Handle;
        }

        if (!string.IsNullOrWhiteSpace(Product))
        {
            return Product;
        }

        return !string.IsNullOrWhiteSpace(Plan) ? Plan : null;
    }

    public string? ResolveIdempotencyKey()
    {
        return !string.IsNullOrWhiteSpace(IdempotencyKey) ? IdempotencyKey : null;
    }
}
