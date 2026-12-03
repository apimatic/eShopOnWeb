using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Links an eShop identity to its Mindbody client. The primary key (the eShop user id) is the claim
/// that makes the client get created exactly once, even when two requests race.
/// </summary>
public class StudioClientLink
{
    public const string Creating = "Creating";
    public const string Ready = "Ready";

    public string UserId { get; set; } = string.Empty;
    public string State { get; set; } = Creating;
    public string? MindbodyClientId { get; set; }
    public long? MindbodyUniqueId { get; set; }
    public int? HomeLocationId { get; set; }
    /// <summary>Optimistic concurrency token for takeover of a stale claim.</summary>
    public int Version { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
