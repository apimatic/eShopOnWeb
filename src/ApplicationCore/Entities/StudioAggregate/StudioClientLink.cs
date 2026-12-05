using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Links an eShop identity (by user name) to its Mindbody client. The row is inserted
/// (with no client id) before the client is created, so it also serves as the
/// "creating" claim: a second concurrent first booking is refused by the primary key.
/// </summary>
public class StudioClientLink
{
    public string Username { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public DateTime CreatedUtc { get; set; }
}
