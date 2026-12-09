using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Claim + link between an eShop identity and its Mindbody client. The primary key (UserKey) is the claim:
/// a second insert for the same user is refused by the store.
/// </summary>
public class StudioClientLink
{
    public string UserKey { get; set; } = string.Empty;
    /// <summary>Pending | Done</summary>
    public string State { get; set; } = "Pending";
    public string? MindbodyClientId { get; set; }
    public long? MindbodyUniqueId { get; set; }
    public int HomeLocationId { get; set; }
    /// <summary>The outcome of the AddClient call is unknown; the next owner must re-read before writing.</summary>
    public bool Unknown { get; set; }
    public int Version { get; set; }
    public DateTime UpdatedUtc { get; set; }
}
