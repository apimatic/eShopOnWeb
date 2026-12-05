using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// The Mindbody client created for an eShop identity. One row per user, created once.
/// The primary key is the claim that prevents two concurrent first bookings creating two clients.
/// </summary>
public class StudioClient
{
    public const string StatusPending = "Pending";
    public const string StatusReady = "Ready";

    /// <summary>Upper-cased eShop user name (primary key).</summary>
    public string UserKey { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string Status { get; set; } = StatusPending;
    public string? MindbodyClientId { get; set; }
    public long? MindbodyUniqueId { get; set; }
    public int HomeLocationId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Optimistic concurrency token, incremented by every write.</summary>
    public int Version { get; set; }
}
