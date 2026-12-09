using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Links an eShop identity to its studio (Mindbody) client. The primary key is the
/// normalised identity, so two concurrent first bookings cannot both create the client.
/// </summary>
public class StudioClientLink
{
    public const string Pending = "Pending";
    public const string Ready = "Ready";

    public string IdentityKey { get; set; } = string.Empty;
    public string MindbodyClientId { get; set; } = string.Empty;
    public int HomeLocationId { get; set; }
    public string Status { get; set; } = Pending;
    public DateTimeOffset UpdatedAt { get; set; }
}
