using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Durable per-user, per-plan claim for one Maxio subscription create.
/// A null MaxioSubscriptionId means a create is in progress or its outcome is unknown.
/// </summary>
public sealed class MaxioSubscriptionClaim
{
    public string UserId { get; set; } = string.Empty;

    public string PlanHandle { get; set; } = string.Empty;

    public int? MaxioSubscriptionId { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
