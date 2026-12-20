namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// The handle of a plan offered by the configured product family. When
    /// omitted, the first eligible plan from that family is used.
    /// </summary>
    public string? PlanHandle { get; set; }
}
