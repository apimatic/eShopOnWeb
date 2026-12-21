namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// The plan (Maxio product) handle to subscribe to — the only caller-supplied field.
    /// Validated against the configured product family's listing before any write.
    /// </summary>
    public string PlanHandle { get; set; } = string.Empty;

    /// <summary>
    /// The caller's eShopOnWeb username. Assigned server-side from the JWT in AddRoute —
    /// never accepted from the request body.
    /// </summary>
    public string UserName { get; set; } = string.Empty;
}