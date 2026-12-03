using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Studio;

/// <summary>
/// The studio (Mindbody) client created once from an eShop identity.
/// The primary key is the eShop user name, so a second concurrent first booking cannot claim it twice.
/// </summary>
public class StudioClient
{
    public const string PENDING = "Pending";
    public const string ACTIVE = "Active";

    public string UserName { get; set; } = string.Empty;
    public string State { get; set; } = PENDING;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public int Version { get; set; }
}
