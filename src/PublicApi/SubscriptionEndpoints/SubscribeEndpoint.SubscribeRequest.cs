using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Body of POST /api/subscriptions. Optional: sending no body subscribes the caller to the
/// configured default plan (Maxio:DefaultProductHandle, or the family's only plan).
/// </summary>
public class SubscribeRequest : BaseRequest
{
    /// <summary>The handle of the plan to subscribe to. Optional when a default is configured.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Optional add-on components to attach at signup (e.g. metered usage).</summary>
    public List<SubscribeComponentOption>? Components { get; set; }
}

/// <summary>A component to attach at signup, addressed by handle.</summary>
public class SubscribeComponentOption
{
    /// <summary>The component handle within the configured product family (e.g. "api-call").</summary>
    public string Handle { get; set; } = string.Empty;

    /// <summary>Quantity: initial balance for metered components, allocated quantity for quantity-based components. Required, positive.</summary>
    public decimal? Quantity { get; set; }
}