using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Links an eShop identity (user name) to its Mindbody client. The user name is the primary key, so a
/// second concurrent "create the client" claim is refused by the store.
/// </summary>
public class StudioClientLink
{
    public const string Pending = "Pending";
    public const string Linked = "Linked";

    public string UserName { get; set; } = string.Empty;
    public string State { get; set; } = Pending;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
