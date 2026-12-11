using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Subscriptions;

/// <summary>
/// Maps an eShopOnWeb user to its Maxio subscription. One subscription per user; the primary key
/// (<see cref="UserKey"/>) is the duplicate-prevention claim taken before the Maxio call.
/// </summary>
public class MaxioSubscriptionClaim
{
    public string UserKey { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public int? MaxioSubscriptionId { get; set; }
    public LinkStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
