using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// The studio (Mindbody) client created once for an eShop identity.
/// The primary key is the shopper's user name, so a second creation attempt is refused by the store.
/// </summary>
public class StudioClient
{
    public const string PendingStatus = "Pending";
    public const string ReadyStatus = "Ready";

    public string ShopperUserName { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public string Status { get; set; } = PendingStatus;
    public DateTime CreatedUtc { get; set; }
}
