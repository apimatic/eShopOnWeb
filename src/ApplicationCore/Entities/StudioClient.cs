using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// The studio (Mindbody) client created once for an eShop identity.
/// The primary key is the eShop user name, so the store refuses a second claim for the same user.
/// </summary>
public class StudioClient
{
    public string UserName { get; set; } = string.Empty;
    public StudioClientState State { get; set; } = StudioClientState.Pending;
    /// <summary>The Mindbody client id (RSSID) once the client exists.</summary>
    public string? MindbodyClientId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public int HomeLocationId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public Guid Version { get; set; } = Guid.NewGuid();
}

public enum StudioClientState
{
    Pending = 0,
    Created = 1,
    Unknown = 2
}
