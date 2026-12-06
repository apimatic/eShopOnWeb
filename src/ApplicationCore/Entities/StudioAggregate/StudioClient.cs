using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Maps an eShop identity to its client record in the studio (Mindbody). The row is inserted
/// (state Creating) before the client is created at the studio, so a second request for the same
/// user is refused by the primary key.
/// </summary>
public class StudioClient
{
    public string BuyerUserName { get; set; } = string.Empty; // lower-cased JWT user name (PK)
    public string MindbodyClientId { get; set; } = string.Empty; // the id we chose when creating the client
    public int HomeLocationId { get; set; }
    public StudioClientState State { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public enum StudioClientState { Creating = 0, Active = 1 }
