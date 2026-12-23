namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Identifies the plan to subscribe to. Supply the plan's handle (preferred - it is stable) or its id, as
/// returned by <c>GET api/subscription-plans</c>. The subscriber is always the caller identified by the bearer
/// token; it cannot be set in the request.
/// </summary>
public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan, for example the <c>handle</c> of an item from <c>GET api/subscription-plans</c>.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Id of the plan. Ids are reassigned when the catalog is re-seeded, so prefer <see cref="PlanHandle"/>.</summary>
    public long? PlanId { get; set; }

    /// <summary>Alias of <see cref="PlanHandle"/> using the billing system's own term for a plan.</summary>
    public string? ProductHandle { get; set; }

    /// <summary>Alias of <see cref="PlanId"/> using the billing system's own term for a plan.</summary>
    public long? ProductId { get; set; }
}
