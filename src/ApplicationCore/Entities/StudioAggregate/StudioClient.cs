using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// The studio (Mindbody) client created once for an eShop identity. The primary key is the claim that
/// stops two concurrent first bookings from creating the client twice.
/// </summary>
public class StudioClient
{
    public const string Pending = "Pending";
    public const string Active = "Active";

    /// <summary>Normalised (upper-case) eShop user name.</summary>
    public string UserName { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public string Status { get; set; } = Pending;
    public DateTime CreatedUtc { get; set; }
}
