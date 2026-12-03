using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// The studio (Mindbody) client created for an eShop identity. The primary key is the eShop user name,
/// so a second claim for the same shopper is refused by the store.
/// </summary>
public class StudioClient
{
    public const string CLAIMED = "Claimed";
    public const string CREATED = "Created";

    public string Username { get; set; } = string.Empty;
    /// <summary>The unique id handed to Mindbody when creating the client (it refuses a reused value).</summary>
    public string NewId { get; set; } = string.Empty;
    public string State { get; set; } = CLAIMED;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;
}
