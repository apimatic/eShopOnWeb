namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>The API handle of a plan in the configured Maxio product family.</summary>
    public string? PlanHandle { get; set; }
}
