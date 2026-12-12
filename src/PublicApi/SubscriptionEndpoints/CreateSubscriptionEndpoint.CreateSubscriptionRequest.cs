namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of a plan returned by GET /api/subscription-plans (e.g. "eshop-pro").</summary>
    public string PlanHandle { get; set; } = string.Empty;

    /// <summary>Optional; used only when the shopper's billing account is first created.</summary>
    public string? FirstName { get; set; }

    /// <summary>Optional; used only when the shopper's billing account is first created.</summary>
    public string? LastName { get; set; }
}
