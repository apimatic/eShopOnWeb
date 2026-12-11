using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Maps an eShopOnWeb user to a Maxio subscription. The composite primary key (UserId, PlanHandle) doubles as
/// the duplicate-prevention claim: the row is inserted BEFORE any Maxio write, and the store refuses a second claim.
/// </summary>
public class UserSubscription
{
    public const string StatusPending = "Pending";
    public const string StatusActive = "Active";

    public string UserId { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string SubscriptionReference { get; set; } = string.Empty;
    public string Status { get; set; } = StatusPending;
    public int? MaxioCustomerId { get; set; }
    public int? MaxioSubscriptionId { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}
