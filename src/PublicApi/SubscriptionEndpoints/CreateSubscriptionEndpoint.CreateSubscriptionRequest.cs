using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan to subscribe to. Optional — when omitted, the configured
    /// product family's first available plan is used.
    /// </summary>
    public string? PlanHandle { get; set; }

    /// <summary>
    /// Optional add-on components (handles must belong to the configured product family).
    /// </summary>
    public List<CreateSubscriptionComponentOption>? Components { get; set; }
}

public class CreateSubscriptionComponentOption
{
    public string Handle { get; set; } = string.Empty;
    public int? Quantity { get; set; }
}