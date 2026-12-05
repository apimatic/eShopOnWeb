using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// The studio (Mindbody) client created once for an eShop identity. The row is the claim
/// that stops two concurrent first bookings both creating the client.
/// </summary>
public class StudioClient
{
    public const string PENDING = "Pending";
    public const string READY = "Ready";

    public string UserName { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public string Status { get; set; } = PENDING;
    public string Version { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}
