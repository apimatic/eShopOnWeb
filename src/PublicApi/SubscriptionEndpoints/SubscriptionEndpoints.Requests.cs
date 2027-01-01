using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Body of POST /api/subscriptions. The plan handle is optional (a configured default applies).</summary>
public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
    // Accepted aliases for the same value.
    public string? ProductHandle { get; set; }
    public string? Handle { get; set; }

    public string? Resolved => PlanHandle ?? ProductHandle ?? Handle;
}

/// <summary>Body of POST /api/subscriptions/{id}/switch: the handle of the plan to move to.</summary>
public class SwitchSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
    public string? NewPlanHandle { get; set; }
    public string? ProductHandle { get; set; }
    public string? Handle { get; set; }

    public string? Resolved => PlanHandle ?? NewPlanHandle ?? ProductHandle ?? Handle;
}
