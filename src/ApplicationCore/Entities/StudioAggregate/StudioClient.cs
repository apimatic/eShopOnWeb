using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;

/// <summary>
/// Links an eShop identity (by user name) to its Mindbody client. The row is inserted as
/// <see cref="StudioClientState.Pending"/> before Mindbody is called, so a primary-key violation
/// rejects a second concurrent or resent first booking.
/// </summary>
public class StudioClient
{
    public string UserName { get; set; } = string.Empty;
    public string? MindbodyClientId { get; set; }
    public StudioClientState State { get; set; }
    public int HomeLocationId { get; set; }
    public DateTime CreatedUtc { get; set; }
    public Guid Version { get; set; }
}

public enum StudioClientState
{
    Pending = 0,
    Active = 1
}
