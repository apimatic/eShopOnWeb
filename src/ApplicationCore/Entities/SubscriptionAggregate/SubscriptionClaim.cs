using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Owned claim that serialises "enrol this user in this plan". The composite primary
/// key (user id + plan handle) makes a double-click on the same plan impossible to
/// claim twice, even with the in-memory provider.
/// </summary>
public class SubscriptionClaim
{
    public string UserId { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public int? MaxioSubscriptionId { get; set; }
    public string State { get; set; } = ClaimStates.Pending;
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
