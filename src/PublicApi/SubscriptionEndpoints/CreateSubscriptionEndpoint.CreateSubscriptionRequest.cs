namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Request to subscribe the authenticated user to a plan. The body is optional:
/// when no plan is specified, the first plan in the configured Maxio product
/// family is used.
/// </summary>
public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan to subscribe to (e.g. "eshop-pro"). Preferred over
    /// <see cref="ProductId"/> because handles are stable across Maxio re-seeds.
    /// </summary>
    public string? ProductHandle { get; set; }

    /// <summary>Id of the plan to subscribe to. Used only when <see cref="ProductHandle"/> is null.</summary>
    public int? ProductId { get; set; }
}