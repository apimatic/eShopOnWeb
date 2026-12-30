using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeBody
{
    /// <summary>Handle of the plan to subscribe to (must be offered by the configured product family).</summary>
    public string? PlanHandle { get; set; }
}

public class SwitchBody
{
    /// <summary>Handle of the plan to move the subscription to.</summary>
    public string? PlanHandle { get; set; }
}

public record SubscriptionUserRequest(string UserName, CancellationToken Ct);
public record SubscribeRequest(string UserName, string? PlanHandle);
public record SubscriptionSwitchRequest(string UserName, int SubscriptionId, string? PlanHandle);
public record SubscriptionCancelRequest(string UserName, int SubscriptionId);
