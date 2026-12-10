using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Links an eShop identity (user name) to its Mindbody client. The primary key is the claim that
/// stops two concurrent first bookings from creating two studio clients.
/// </summary>
public class StudioClient
{
    public const string CREATING = "Creating";
    public const string READY = "Ready";

    public string UserName { get; set; } = string.Empty;
    public string Status { get; set; } = CREATING;
    public string? MindbodyClientId { get; set; }
    public int HomeLocationId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public Guid Version { get; set; } = Guid.NewGuid();
}
