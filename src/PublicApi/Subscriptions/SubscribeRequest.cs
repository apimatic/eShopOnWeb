namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public class SubscribeRequest : BaseRequest
{
    /// <summary>
    /// Handle of a plan returned by GET /api/subscription-plans. When omitted, the
    /// first plan offered by the configured product family is used.
    /// </summary>
    public string? PlanHandle { get; set; }
}
