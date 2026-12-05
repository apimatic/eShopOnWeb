using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// The studio (Mindbody) client created once for an eShop identity. The key is the eShop username, so a
/// second concurrent creation is refused by the store.
/// </summary>
public class StudioClient
{
    public string Username { get; set; } = string.Empty;
    /// <summary>Deterministic id sent to Mindbody as <c>NewId</c>; lets an unknown outcome be reconciled.</summary>
    public string NewId { get; set; } = string.Empty;
    public string State { get; set; } = StudioStates.Pending;
    public string? MindbodyClientId { get; set; }
    public long? MindbodyUniqueId { get; set; }
    public DateTime StartedUtc { get; set; }
    public DateTime? UpdatedUtc { get; set; }
}
