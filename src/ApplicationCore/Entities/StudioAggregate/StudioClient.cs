using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Links an eShop identity (the JWT user name) to its studio (Mindbody) client. The primary key is the
/// user name, so a second concurrent "create client" claim for the same shopper is refused by the store.
/// </summary>
public class StudioClient
{
    public const string PENDING = "Pending";
    public const string ACTIVE = "Active";

    public string UserName { get; set; } = string.Empty;
    public string Status { get; set; } = PENDING;
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public int HomeLocationId { get; set; }
    public string? MindbodyClientId { get; set; }
    public long? MindbodyUniqueId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}
