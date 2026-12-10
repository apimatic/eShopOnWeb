using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

public enum StudioClientState { Creating = 0, Ready = 1 }

/// <summary>
/// The studio (Mindbody) client created once for an eShop identity. The primary key is the claim:
/// a second concurrent creation for the same shopper is refused by the store.
/// </summary>
public class StudioClient
{
    public string ShopperKey { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public StudioClientState State { get; set; }
    public DateTime CreatedUtc { get; set; }
}
