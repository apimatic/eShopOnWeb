using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Claim and record of the Mindbody client created for an eShop shopper. The primary key is the shopper,
/// so a second concurrent "create" for the same shopper is refused by the store.
/// </summary>
public class StudioClientLink
{
    public const string Claimed = "Claimed";
    public const string Linked = "Linked";

    public string ShopperKey { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int HomeLocationId { get; set; }
    public string Status { get; set; } = Claimed;
    public DateTime ClaimedUtc { get; set; }
    /// <summary>Concurrency token: bumped on every transition so only one racing writer wins.</summary>
    public int Version { get; set; }
}
