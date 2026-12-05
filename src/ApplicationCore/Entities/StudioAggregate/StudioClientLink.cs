using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Claim and result of creating the studio (Mindbody) client for one eShop identity.
/// The primary key is the normalized user name, so a second creation is refused by the store.
/// </summary>
public class StudioClientLink
{
    public const string Pending = "Pending";
    public const string Linked = "Linked";

    public string UserName { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    public string? MindbodyClientId { get; set; }
    public DateTime ClaimedUtc { get; set; }
    /// <summary>Optimistic concurrency token, incremented by hand on every state change.</summary>
    public int Version { get; set; }
}
